namespace StudioX.Engine;

using System.Text;
using StudioX.Foundation;

/// <summary>仅从选择的工程根目录和常用 MDK 子目录发现目标。检测和预览不写文件。</summary>
public static class LegacyMdkService
{
    public const string Generator = "Keil MDK";
    public static string Manufacturer(string device) =>
        Stm32DownloadCatalog.FindProfile(device) != null || CubeMxDeviceCatalog.Resolve(device) != null ? "STMicroelectronics" :
        VendorHardware.ArteryMemory(device) != null ? "ArteryTek" :
        VendorGdHardware.Find(device) != null ? "GigaDevice" :
        VendorPyHardware.FlashKiB(device) > 0 ? "Puya" : "未记录";

    private static readonly string[] Folders = ["", "MDK-ARM", "MDK", "Keil", "Keil5", "MDK5", "MDK_V5",
        "MDK_V4", "Project", "Project/MDK-ARM", "Project/MDK_V5", "Project/MDK_V4", "Project/MDK",
        "Project/Keil", "User", "Projects/MDK-ARM", "ARM", "RVMDK"];
    private static bool ProjectFile(string path) => Path.GetExtension(path).ToLowerInvariant() is ".uvprojx" or ".uvproj";

    // 老标准库把多个目标放在同一个 SDK 下。只在用户明确打开含 Libraries 的共同根目录时查找约定的子树。
    private static bool SdkFolder(string folder)
    {
        var parts = folder.Split('/');
        return parts.Length is >= 3 and <= 5 && parts[0].Equals("Project", StringComparison.OrdinalIgnoreCase) &&
            parts[^1].Equals("MDK-ARM", StringComparison.OrdinalIgnoreCase) &&
            (parts[1].EndsWith("_Examples", StringComparison.OrdinalIgnoreCase) ||
             parts.Length == 3 && parts[1].EndsWith("_Template", StringComparison.OrdinalIgnoreCase)) &&
            parts.All(part => part.Length != 0 && part is not ("." or ".."));
    }

    private static IEnumerable<string> SdkFolders(string root, CancellationToken token)
    {
        if (!Directory.Exists(PathBoundary.Resolve(root, "Libraries")) ||
            !Directory.Exists(PathBoundary.Resolve(root, "Project")))
        {
            yield break;
        }
        var pending = new Queue<(string Folder, int Depth)>();
        pending.Enqueue(("Project", 0));
        var remaining = 2048;
        while (pending.TryDequeue(out var item))
        {
            foreach (var child in Directory.EnumerateDirectories(PathBoundary.Resolve(root, item.Folder)))
            {
                token.ThrowIfCancellationRequested();
                if (--remaining < 0)
                {
                    throw new StudioXException("MDK_LIMIT", "SDK 例程目录过多，请缩小工程范围。");
                }
                var relative = item.Folder + "/" + Path.GetFileName(child);
                if (item.Depth == 0 && !SdkFolder(relative + "/MDK-ARM"))
                {
                    continue;
                }
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }
                if (SdkFolder(relative))
                {
                    yield return relative;
                }
                else if (item.Depth < 3 && !item.Folder.EndsWith("_Template", StringComparison.OrdinalIgnoreCase))

                {
                    pending.Enqueue((relative, item.Depth + 1));
                }
            }
        }
    }

    private static bool KnownFolder(string file)
    {
        var folder = Path.GetDirectoryName(file)!.Replace('\\', '/');
        return Folders.Contains(folder, StringComparer.OrdinalIgnoreCase) || SdkFolder(folder);
    }

    internal static bool Valid(VendorProjectSettings settings, string device) =>
        settings is { Generator: Generator, TargetName.Length: > 0 and <= 256 } &&
        !settings.TargetName.Any(char.IsControl) && !string.IsNullOrWhiteSpace(settings.TargetName) &&
        ProjectFile(settings.ConfigurationFile) && !settings.ConfigurationFile.Contains('\\') &&
        KnownFolder(settings.ConfigurationFile) &&
        IsPart(device) && (settings.MdkDevice is null || settings.CubeMxFile is not null && IsPart(settings.MdkDevice)) &&
        (settings.CubeMxFile is null || settings.CubeMxFile == Path.GetFileName(settings.CubeMxFile) &&
            Path.GetExtension(settings.CubeMxFile).Equals(".ioc", StringComparison.OrdinalIgnoreCase));

    private static bool IsPart(string part) =>
        part.Length is > 0 and <= 100 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static async Task<bool> IsMdkExportAsync(string root, string file, CancellationToken token)
    {
        var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, file), 8 * 1024 * 1024, "CUBEMX_IOC", token);
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8);
        bool found = false;
        while (reader.ReadLine() is { } line)
        {
            if (!line.StartsWith("ProjectManager.TargetToolchain=", StringComparison.Ordinal))
            {
                continue;
            }
            if (found || !line.Split('=', 2)[1].Trim().StartsWith("MDK-ARM", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            found = true;
        }
        return found;
    }

    internal static async Task<IReadOnlyList<LegacyMdkTarget>> DiscoverAsync(string root, CancellationToken token)
    {
        var results = new List<LegacyMdkTarget>();
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var folder in Folders.Concat(SdkFolders(root, token)))
        {
            token.ThrowIfCancellationRequested();
            var path = folder == "" ? root : PathBoundary.Resolve(root, folder);
            if (!Directory.Exists(path))
            {
                continue;
            }
            foreach (var file in Directory.EnumerateFiles(path))
            {
                token.ThrowIfCancellationRequested();
                if (++count > 50000)
                {
                    throw new StudioXException("MDK_LIMIT", "目录文件过多，请选择单个 MDK 工程根目录。");
                }
                if (!ProjectFile(file))
                {
                    continue;
                }
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (!files.Add(relative) || files.Count > 16)

                {
                    throw new StudioXException("PROJECT_AMBIGUOUS", "MDK 工程文件重复或过多，请选择单个源码根目录。");
                }
                results.AddRange(await LegacyMdkReader.ListAsync(root, relative, token));
                if (results.Count > 128)
                {
                    throw new StudioXException("MDK_LIMIT", "目标过多，请选择单个 MDK 工程。");
                }
            }
        }
        return results.OrderBy(t => t.File, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static async Task<ProjectOpenPlan> ReopenAsync(string root, ProjectManifest project, bool review, CancellationToken token)
    {
        var settings = project.Vendor!;
        var targets = await DiscoverAsync(root, token);
        if (targets.Count == 0)
        {
            throw new StudioXException("MDK_TARGET", $"找不到 {settings.ConfigurationFile}，请检查原工程。");
        }
        var current = new LegacyMdkTarget(settings.ConfigurationFile, settings.TargetName!, settings.MdkDevice ?? project.DeviceId);
        if (review || !targets.Contains(current))
        {
            return new(root, project, Mdk: targets);
        }
        // 老清单尚未完成一次性转换。只预选以前保存的目标，仍由导入事务创建根入口。
        return new(root, project, Mdk: [current]);
    }

    public static Task<ProjectManifest> PreviewAsync(string directory, LegacyMdkTarget target, CancellationToken token = default) =>
        Task.Run(() => PreviewCoreAsync(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), target, token), token);

    private static async Task<ProjectManifest> PreviewCoreAsync(string root, LegacyMdkTarget target, CancellationToken token)
    {
        var marker = ProjectDirectoryInspector.FindGraphicalMarker(root, token);
        var settings = new VendorProjectSettings(target.File, Generator, target.Name, marker);
        if (!Valid(settings, target.Device))
        {
            throw new StudioXException("MDK_TARGET", "请从所选目录选择有效的 MDK 目标。");
        }
        var origin = await CheckOriginAsync(root, settings, target.Device, token);
        var device = SelectedDevice(target.Device, origin);
        var plan = await ConvertAsync(root, target, token);
        settings = settings with
        {
            MdkDevice = device == target.Device ? null : target.Device,
            MdkBuildOnly = LegacyMdkHardware.Restriction(device, plan) != null,
            CMakeTarget = ArmCMakeTarget.From(device, plan)
        };
        var project = new ProjectManifest(1, Path.GetFileNameWithoutExtension(target.File), "", "", "", device,
            "", CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId,
            ProjectKind.Vendor, EntryFile: plan.EntryFile, Vendor: settings);
        VendorProjectService.Validate(root, project);
        LegacyMdkOutput.RequireFree(root);
        return project;
    }

    internal static async Task<CubeMxIdentity?> CheckOriginAsync(string root, VendorProjectSettings settings, string device, CancellationToken token)
    {
        var marker = ProjectDirectoryInspector.FindGraphicalMarker(root, token);
        if (marker != settings.CubeMxFile || marker is not null && !await IsMdkExportAsync(root, marker, token))

        {
            throw new StudioXException("MDK_CHANGED", "工程的图形配置或导出工具链已变化，请重新核对工程来源。");
        }
        if (marker is null)
        {
            return null;
        }
        var identity = await CubeMxIdentity.ReadAsync(root, token);
        var raw = settings.MdkDevice ?? device;
        if (!SamePart(raw, identity.Device))

        {
            throw new StudioXException("MDK_CONFLICT", $"{marker} 的 {identity.Device} 与 MDK 目标 {raw} 不一致。");
        }
        return identity;
    }

    // 只用同一器件的明确订货号补全短名。不能丢弃封装或安全选项、硅片修订等有意义的后缀。
    private static bool SamePart(string raw, string cube)
    {
        if (raw.Equals(cube, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (Stm32DownloadCatalog.FindProfile(raw) is not { } profile ||
            Stm32DownloadCatalog.FindProfile(cube)?.Id != profile.Id)
        {
            return false;
        }
        if (profile.Id.Equals(raw, StringComparison.OrdinalIgnoreCase) ||
            profile.Id.Equals(cube, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        static string Part(string value) => value.EndsWith("TR", StringComparison.OrdinalIgnoreCase)
            ? value[..^2].ToUpperInvariant() : value.ToUpperInvariant();
        var a = Part(raw);
        var b = Part(cube);
        return a == b || a.Length > 12 && a.Length == b.Length && a[..12] == b[..12] && a[13..] == b[13..] &&
            (a[12] == 'X' || b[12] == 'X');
    }

    private static string SelectedDevice(string raw, CubeMxIdentity? cube) =>
        cube is not null && Stm32DownloadCatalog.FindProfile(cube.Device) is { } part &&
        (part.Id.Equals(raw, StringComparison.OrdinalIgnoreCase) || raw.Length > 12 && raw[12] is 'x' or 'X'
            && cube.Device.Length > 12 && char.IsAsciiDigit(cube.Device[12])) ? cube.Device : raw;

    internal static async Task<VendorBuildPlan> ReadPlanAsync(string root, VendorProjectSettings settings, string device, CancellationToken token)
    {
        var origin = await CheckOriginAsync(root, settings, device, token);
        var raw = settings.MdkDevice ?? device;
        if (SelectedDevice(raw, origin) != device)

        {
            throw new StudioXException("MDK_CHANGED", "CubeMX 料号已更新，请重新打开工程核对 MDK 目标。");
        }
        var target = new LegacyMdkTarget(settings.ConfigurationFile, settings.TargetName!, raw);
        return await ConvertAsync(root, target, token);
    }

    internal static async Task<VendorBuildPlan> ConvertAsync(string root, LegacyMdkTarget target, CancellationToken token)
    {
        var device = target.Device;
        var input = await LegacyMdkReader.ReadAsync(root, target, token);
        var plan = new VendorBuildPlan(input.EntryFile, "mdk-memory.ld", input.Sources, input.IncludeDirectories, input.Defines,
            input.CpuFlags, input.FlashOrigin, input.FlashBytes, input.RamOrigin, input.RamBytes, input.Standard, input.Optimization)
        {
            Mdk = await LegacyMdkRuntime.CreateAsync(root, target.Name, input, token)
        };
        VendorBuildInputs.Validate(root, plan);
        CheckDevice(device, plan, input.ExtraRamOrigin, input.ExtraRamBytes);
        return plan;
    }

    internal static void CheckDevice(string device, VendorBuildPlan plan, uint extraRamOrigin = 0, uint extraRamBytes = 0)
    {
        VendorHardware.CheckExport(device, plan);
        LegacyMdkHardware.CheckTarget(device, plan);
        if (Stm32DownloadCatalog.FindProfile(device) is { } chip &&
            (!plan.CpuFlags.Contains("-mcpu=" + chip.GccCpu) ||
             !chip.HasFpu && plan.CpuFlags.Any(f => f.StartsWith("-mfpu=", StringComparison.Ordinal)) ||
             !Fits(plan.FlashOrigin, plan.FlashBytes, chip.FlashOrigin, chip.FlashBytes) &&
             !Fits(plan.FlashOrigin, plan.FlashBytes, chip.RamOrigin, chip.RamBytes) ||
             extraRamOrigin >= 0x20000000 && !Fits(extraRamOrigin, extraRamBytes, chip.RamOrigin, chip.RamBytes) ||
             !Fits(plan.RamOrigin, plan.RamBytes, chip.RamOrigin, chip.RamBytes)))

        {
            throw new StudioXException("MDK_CONFLICT", $"MDK 声明的 CPU 或内存范围与 {device} 的已知布局冲突。");
        }
        static bool Fits(uint origin, uint length, uint start, uint size) =>
            origin >= start && length > 0 && (ulong)origin + length <= (ulong)start + size;
    }
}
