namespace StudioX.Engine;

using System.Text.Json;
using System.Text.Json.Nodes;
using StudioX.Foundation;

/// <summary>静态厂商工程跟随原厂导出，已转换的 ARM 工程使用用户维护的根 CMake。</summary>
public static class VendorProjectService
{
    internal static Task<VendorProjectInspection> InspectAsync(string root, CancellationToken token) =>
        VendorProjectInspector.InspectAsync(root, ProjectDirectoryInspector.FindMarker(root, token), token);

    internal static VendorBuildPlan? Validate(string root, ProjectManifest project)
    {
        if (project.Kind != ProjectKind.Vendor || project.Vendor is not { } settings ||
            project.ToolsetId != CubeMxImportService.ToolsetId || project.ToolsetVersion != CubeMxImportService.ToolsetVersion ||
            project.CompilerId != CubeMxImportService.CompilerId || project.CubeMx is not null || project.Zephyr is not null ||
            project.Pic is not null || project.Arduino is not null || project.MicroPython is not null ||
            project.GraphicalConfiguration is not null || project.Espressif is not null || project.PinMapping is not null ||
            project.Logic is not null || project.DevelopmentComponents is not null || project.PackId != "" ||
            project.PackVersion != "" || project.PackContentHash != "" || project.TemplateId != "" ||
            string.IsNullOrWhiteSpace(project.Name) || project.Name.Any(char.IsControl) || string.IsNullOrEmpty(project.EntryFile) ||
            !(Path.GetFileName(project.EntryFile).Equals("main.c", StringComparison.OrdinalIgnoreCase) ||
              settings.Generator == LegacyMdkService.Generator &&
              Path.GetFileName(project.EntryFile).ToLowerInvariant() is "main.cpp" or "main.cc" or "main.cxx") ||
            string.IsNullOrEmpty(project.DeviceId) || string.IsNullOrEmpty(settings.ConfigurationFile) ||
            project.Name != Path.GetFileNameWithoutExtension(settings.ConfigurationFile) ||
            !ValidSource(settings, project.DeviceId))

        {
            throw new StudioXException("VENDOR_SETTINGS", "厂商工程清单无效，请核对工程来源和内置 ARM 工具集。");
        }
        _ = PathBoundary.Resolve(root, project.EntryFile);
        if (settings.CubeMxFile is { } ioc)
        {
            _ = PathBoundary.Resolve(root, ioc);
        }
        if (settings.CMakeTarget is { } target)
        {
            if (settings.Generator is not (LegacyMdkService.Generator or "AT32 Work Bench" or "PY32Studio"))

            {
                throw new StudioXException("VENDOR_SETTINGS", "工程来源不支持独立 ARM CMake。");
            }
            return target.Resolve(project);
        }
        _ = PathBoundary.Resolve(root, settings.ConfigurationFile);
        return null;
    }

    private static bool ValidSource(VendorProjectSettings settings, string device) =>
        settings.Generator == LegacyMdkService.Generator ? LegacyMdkService.Valid(settings, device) :
        settings.CubeMxFile is null && settings.MdkDevice is null &&
        (!settings.MdkBuildOnly || settings.TargetName != null || settings.StandaloneCMake) &&
        (settings.TargetName == null || settings.Generator is "AT32 Work Bench" or "PY32Studio" &&
            settings.TargetName.Length is > 0 and <= 256 && !settings.TargetName.Any(char.IsControl)) &&
        settings.ConfigurationFile == Path.GetFileName(settings.ConfigurationFile) &&
        GraphicalProjectAdapter.FromFile(settings.ConfigurationFile) is { } adapter &&
        adapter != GraphicalProjectAdapter.CubeMx && adapter.Generator == settings.Generator &&
        VendorProjectInspector.IsDevice(device, adapter.DevicePrefix);

    private static async Task<VendorBuildPlan> ReadPlanAsync(string root, VendorProjectInspection inspection, CancellationToken token)
    {
        var plan = inspection.Generator == "GD32 Embedded Builder"
            ? await VendorGdProject.ReadAsync(root, inspection, token)
            : await VendorMdkProject.ReadAsync(root, inspection, token);
        VendorBuildInputs.Validate(root, plan);
        VendorHardware.CheckExport(inspection.DeclaredDevice, plan);
        return plan;
    }

    // 导出中断后仍可回到厂商软件重新生成。仅此入口不要求已存在完整的 MDK/CDT 构建描述。
    public static async Task<(string Path, string? Warning)> ConfigurationForEditorAsync(
        string root, ProjectManifest project, CancellationToken token)
    {
        if (project.Vendor is { Generator: LegacyMdkService.Generator } mdk)
        {
            Validate(root, project);
            var cube = await LegacyMdkService.CheckOriginAsync(root, mdk, project.DeviceId, token)
                ?? throw new StudioXException("MDK_CONFIG", "此 MDK 工程未关联 CubeMX。");
            return (PathBoundary.Resolve(root, cube.IocFile), cube.KeepUserCode == false
                ? "CubeMX 未启用 Keep User Code，重新生成可能清空用户区。" : null);
        }
        var configuration = await MatchAsync(root, project, token, configurationOnly: true);
        return (PathBoundary.Resolve(root, configuration.ConfigurationFile), configuration.RegenerationWarning);
    }

    private static async Task<VendorProjectInspection> MatchAsync(string root, ProjectManifest project, CancellationToken token,
        bool configurationOnly)
    {
        Validate(root, project);
        var inspection = await VendorProjectInspector.InspectAsync(root, ProjectDirectoryInspector.FindMarker(root, token),
            token, configurationOnly);
        if (project.DeviceId != inspection.DeclaredDevice || project.Vendor!.ConfigurationFile != inspection.ConfigurationFile ||
            project.Vendor.Generator != inspection.Generator)

        {
            throw new StudioXException("VENDOR_CHANGED", $"厂商配置已变化，原目标 {project.DeviceId}，当前目标 {inspection.DeclaredDevice}。请用「打开工程」重新选择该目录。");
        }
        return inspection;
    }

    internal static async Task<VendorBuildPlan> EnsureCurrentAsync(string root, ProjectManifest project, CancellationToken token)
    {
        if (Validate(root, project) is { } plan)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(PathBoundary.Resolve(root, LegacyMdkOutput.RelativePath)))

            {
                throw new StudioXException("MDK_OUTPUT", "缺少工程根目录 CMakeLists.txt，请恢复用户维护的文件。不会从 MDK 重新生成。");
            }
            return plan;
        }
        return await ReadExportAsync(root, project, token);
    }

    private static async Task<VendorBuildPlan> ReadExportAsync(string root, ProjectManifest project, CancellationToken token)
    {
        var plan = project.Vendor is { Generator: LegacyMdkService.Generator } mdk
            ? await LegacyMdkService.ReadPlanAsync(root, mdk, project.DeviceId, token)
            : await ReadPlanAsync(root, await MatchAsync(root, project, token, configurationOnly: false), token);
        if (project.EntryFile != plan.EntryFile || project.Vendor!.TargetName != plan.Mdk?.TargetName)

        {
            throw new StudioXException("VENDOR_CHANGED", "入口文件、目标或启动方式已变化，请用「打开工程」重新选择该目录。");
        }
        return plan;
    }

    public static async Task<string> CheckAsync(string root, ProjectManifest project, CancellationToken token)
    {
        var plan = await EnsureCurrentAsync(root, project, token);
        var layout = plan.PrivateLinkerScript is not null ? " · 已在私有链接脚本中扣除重复计算的 TCM" : "";
        var issue = LegacyMdkHardware.Restriction(project.DeviceId, plan);
        var limit = issue != null ? " · 仅构建，" + issue :
            VendorHardware.Supports(project) ? "" : " · 有限支持，下载和调试请使用厂商工具";
        var sram = IsSramLoad(project.DeviceId, plan.FlashOrigin, plan.FlashBytes);
        var memory = sram
            ? $"SRAM 装载 0x{plan.FlashOrigin:X8} + 0x{plan.FlashBytes:X} · RAM 数据 0x{plan.RamOrigin:X8} + 0x{plan.RamBytes:X}"
            : plan.Mdk != null
                ? $"Flash 0x{plan.FlashOrigin:X8} + 0x{plan.FlashBytes:X} · RAM 0x{plan.RamOrigin:X8} + 0x{plan.RamBytes:X}"
                : $"Flash {plan.FlashBytes / 1024} KiB · RAM {plan.RamBytes / 1024} KiB";
        if (plan.CMakeTarget != null)

        {
            return $"{project.DeviceId} · 根目录 CMakeLists.txt · {memory}{limit}";
        }
        return $"{project.DeviceId} · {plan.Sources.Length + (plan.Mdk?.AssemblySources.Count ?? 0)} 个编译单元 · {plan.LinkerScript} · {memory}{layout}{limit}";
    }

    // 旧工程记录里的 FlashOrigin / FlashBytes 是 IROM 装载窗口。只对照已知器件的完整 SRAM 范围解释它。
    public static bool IsSramLoad(string deviceId, ulong origin, ulong bytes) =>
        origin <= uint.MaxValue && bytes is > 0 and <= uint.MaxValue && LegacyMdkCpu.IsSramAddress((uint)origin) &&
        Stm32DownloadCatalog.FindProfile(deviceId) is { } chip &&
        origin >= chip.RamOrigin && origin + bytes <= (ulong)chip.RamOrigin + chip.RamBytes;

    public static async Task<(uint FlashOrigin, uint FlashBytes, uint RamOrigin, uint RamBytes)> ReadMemoryAsync(
        string root, ProjectManifest project, CancellationToken token)
    {
        var plan = await EnsureCurrentAsync(root, project, token);
        return (plan.FlashOrigin, plan.FlashBytes, plan.RamOrigin, plan.RamBytes);
    }

    public static Task<ProjectManifest> PreviewAsync(string directory, VendorProjectInspection inspection, CancellationToken token = default)
        => Task.Run(async () =>
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var plan = await ReadPlanAsync(root, inspection, token);
            if (plan.ExportCMake)
            {
                LegacyMdkOutput.RequireFree(root);
            }
            var project = new ProjectManifest(1, Path.GetFileNameWithoutExtension(inspection.ConfigurationFile), "", "", "",
                inspection.DeclaredDevice, "", CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion,
                CubeMxImportService.CompilerId, ProjectKind.Vendor, EntryFile: plan.EntryFile,
                Vendor: new(inspection.ConfigurationFile, inspection.Generator, plan.Mdk?.TargetName,
                    MdkBuildOnly: LegacyMdkHardware.Restriction(inspection.DeclaredDevice, plan) != null,
                    CMakeTarget: plan.ExportCMake ? ArmCMakeTarget.From(inspection.DeclaredDevice, plan) : null));
            Validate(root, project);
            return project;
        }, token);

    public static Task<ProjectManifest> ImportAsync(string directory, ProjectManifest preview, ProjectManifest? previous = null,
        CancellationToken token = default) => Task.Run(async () =>
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        Validate(root, preview);
        if (previous is not null && (previous.Kind != ProjectKind.Vendor || previous.Vendor?.Generator != preview.Vendor!.Generator))

        {
            throw new StudioXException("VENDOR_CHANGED", "不能覆盖其他来源的工程记录。");
        }
        var path = PathBoundary.Resolve(root, ".studiox/project.json");
        var json = JsonSerializer.Serialize(preview, JsonStore.Options);
        byte[]? before = null;
        if (previous is not null)
        {
            before = await BoundedFile.ReadAllBytesAsync(path, 1024 * 1024, "VENDOR_SETTINGS", token);
            var start = before is [0xef, 0xbb, 0xbf, ..] ? 3 : 0;
            if (JsonNode.Parse(before.AsSpan(start), new JsonNodeOptions { PropertyNameCaseInsensitive = true }) is not JsonObject obj ||
                obj.Deserialize<ProjectManifest>(JsonStore.Options) != previous)

            {
                throw Changed();
            }
            if (previous.Vendor!.StandaloneCMake)
            {
                if (previous != preview)
                {
                    throw Changed();
                }
                await EnsureCurrentAsync(root, previous, token);
                return previous;
            }
            obj["deviceId"] = preview.DeviceId;
            obj["name"] = preview.Name;
            obj["entryFile"] = preview.EntryFile;
            obj["vendor"] = JsonSerializer.SerializeToNode(preview.Vendor, JsonStore.Options);
            json = obj.ToJsonString(JsonStore.Options);
        }
        else if (File.Exists(path))
        {
            throw Changed();
        }

        var plan = await ReadExportAsync(root, preview, token);
        if (plan.ExportCMake != preview.Vendor!.StandaloneCMake ||
            plan.ExportCMake && ArmCMakeTarget.From(preview.DeviceId, plan) != preview.Vendor.CMakeTarget)

        {
            throw Changed();
        }
        if (previous == preview)
        {
            return previous;
        }
        if (plan.ExportCMake)
        {
            LegacyMdkOutput.RequireFree(root);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temp, json, token);
            using var output = plan.ExportCMake ? await LegacyMdkOutput.StageAsync(root, plan, token) : null;
            if (before != null)
            {
                var now = await BoundedFile.ReadAllBytesAsync(path, 1024 * 1024, "VENDOR_SETTINGS", token);
                if (!now.AsSpan().SequenceEqual(before))
                {
                    throw Changed();
                }
            }
            var receipt = PathBoundary.Resolve(root, BuildReceipt.RelativePath);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: before != null);
            output?.Commit();
            if (File.Exists(receipt))
            {
                File.Delete(receipt);
            }
            return preview;
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
        static StudioXException Changed() => new("VENDOR_CHANGED", "工程清单在打开期间发生变化，未覆盖原工程。");
    }, token);
}
