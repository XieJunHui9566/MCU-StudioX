namespace StudioX.Engine;

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>原位接入 CubeMX CMake 工程；仅添加 StudioX 元数据，不重写厂商生成文件。</summary>
public sealed class CubeMxImportService(ToolsetCatalog catalog, BuildService? builds = null)
{
    public const string ToolsetId = "arm.gnu";
    public const string ToolsetVersion = "1.0.0";
    public const string CompilerId = "arm-gnu-15.2.rel1";
    public Task<CubeMxInspection> InspectAsync(string directory, CancellationToken token = default, IProgress<string>? progress = null)
        => Task.Run(() => InspectInBackgroundAsync(directory, token, progress), token);
    internal Task<CubeMxInspection> InspectLayoutAsync(string directory, CancellationToken token, IProgress<string>? progress)
        => Task.Run(() => InspectInBackgroundAsync(directory, token, progress, layoutOnly: true), token);

    private async Task<CubeMxInspection> InspectInBackgroundAsync(string directory, CancellationToken token, IProgress<string>? progress,
        bool layoutOnly = false)
    {
        progress?.Report("读取 CubeMX 器件与工程信息…");
        var root = Path.GetFullPath(directory);
        foreach (var required in new[] { "CMakeLists.txt", "cmake/stm32cubemx/CMakeLists.txt", "cmake/gcc-arm-none-eabi.cmake" })
        {
            if (!File.Exists(PathBoundary.Resolve(root, required)))
            {
                throw new StudioXException("CUBEMX_LAYOUT", $"缺少 {required}。请在 CubeMX 中选择 CMake 开发环境组件、生成代码，并选择工程根目录。");
            }
        }
        var identity = await CubeMxIdentity.ReadAsync(root, token);
        var presets = new List<string>();
        var hasPresets = File.Exists(Path.Combine(root, "CMakePresets.json")) || File.Exists(Path.Combine(root, "CMakeUserPresets.json"));
        if (hasPresets && !layoutOnly)
        {
            // 让 CMake 自己处理预设继承、include 和条件，避免自行猜测预设含义。
            var tools = await catalog.ResolveAsync(ToolsetId, ToolsetVersion, CompilerId, token, progress: progress);
            progress?.Report("读取 CMake 配置预设…");
            using var lease = ToolUsageLease.Acquire(tools.RootDirectory);
            var cmake = tools.Tool("cmake");
            var request = new ProcessRequest(cmake, ["--list-presets=configure"], root,
                TimeSpan.FromSeconds(30), ToolsetEnvironment.Create(tools), RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
            {
                WriteDirectories = []
            };
            ProcessResult result;
            if (OperatingSystem.IsWindows())
            {
                // 预设可递归包含其他文件。让 CMake 在与正式配置一致的只读输入边界内解析，不开放构建区。
                using var sandbox = new WindowsBuildSandbox(cmake, tools.RootDirectory, [], token, readOnlyProject: root);
                result = await sandbox.RunAsync(request with
                {
                    WorkingDirectory = "",
                    Arguments = ["-S", root, .. request.Arguments]
                }, token);
            }
            else
            {
                result = await new ProcessRunner().RunAsync(request, token);
            }
            if (!result.Success)
            {
                throw new StudioXException("CUBEMX_PRESETS", "无法读取 CMake 预设：\n" + result.StandardOutput + result.StandardError);
            }
            foreach (Match match in Regex.Matches(result.StandardOutput, "^\\s+\"([^\"]+)\"", RegexOptions.Multiline))
            {
                presets.Add(match.Groups[1].Value);
            }
            if (presets.Count == 0)
            {
                throw new StudioXException("CUBEMX_PRESETS", "CMake 没有可用的配置预设，请检查预设条件与 hidden 设置。");
            }
        }
        return new(root, identity.Name, identity.Device, identity.IocFile, "cmake/gcc-arm-none-eabi.cmake", presets)
        {
            PresetsPending = layoutOnly && hasPresets,
            KeepUserCode = identity.KeepUserCode
        };
    }

    public static async Task<CubeMxIdentity> EnsureCurrentAsync(string root, ProjectManifest project, CancellationToken token)
    {
        var current = await CubeMxIdentity.ReadAsync(root, token);
        if (!current.IocFile.Equals(project.CubeMx?.IocFile, StringComparison.OrdinalIgnoreCase) ||
            !current.Device.Equals(project.DeviceId, StringComparison.OrdinalIgnoreCase) || current.Name != project.Name)
        {
            throw new StudioXException("CUBEMX_CHANGED",
                $"CubeMX 工程信息已变化（{project.Name} / {project.CubeMx?.IocFile} / {project.DeviceId} → {current.Name} / {current.IocFile} / {current.Device}）。请用「文件 → 打开工程」重新选择该目录，确认后重新编译。");
        }
        return current;
    }

    public Task<ProjectManifest> ImportAsync(string directory, string? configurePreset = null, string buildType = "Debug", CancellationToken token = default,
        IProgress<string>? progress = null)
        => Task.Run(() => ImportInBackgroundAsync(directory, configurePreset, buildType, token, progress, null, null), token);

    /// <summary>仅在用户核对本次预览后更新，旧导入接口仍禁止覆盖工程。</summary>
    public Task<ProjectManifest> ApplyInspectionAsync(CubeMxInspection confirmed, ProjectManifest? previous, string? configurePreset,
        string buildType, CancellationToken token = default, IProgress<string>? progress = null)
        => Task.Run(() => ImportInBackgroundAsync(confirmed.Directory, configurePreset, buildType, token, progress, confirmed, previous), token);

    private async Task<ProjectManifest> ImportInBackgroundAsync(string directory, string? configurePreset, string buildType, CancellationToken token,
        IProgress<string>? progress, CubeMxInspection? confirmed, ProjectManifest? previous)
    {
        if (confirmed?.PresetsPending == true)

        {
            throw new StudioXException("CUBEMX_PRESET", "正在核对 CMake 配置预设，请等待完成。");
        }
        using var lease = builds?.AcquireMaintenance(token);
        var inspection = await InspectAsync(directory, token, progress);
        if (confirmed is not null && (inspection.Device != confirmed.Device || inspection.IocFile != confirmed.IocFile ||
            inspection.Name != confirmed.Name || inspection.KeepUserCode != confirmed.KeepUserCode))
        {
            throw new StudioXException("CUBEMX_CHANGED", "确认期间 .ioc 信息已变化，请重新预览后再导入。");
        }
        if (inspection.ConfigurePresets.Count > 0 && (configurePreset is null || !inspection.ConfigurePresets.Contains(configurePreset)))
        {
            throw new StudioXException("CUBEMX_PRESET", "请选择该工程实际提供的 CMake 配置预设。");
        }
        if (inspection.ConfigurePresets.Count == 0 && configurePreset is not null)
        {
            throw new StudioXException("CUBEMX_PRESET", "工程没有 CMake 配置预设。");
        }
        var settings = new CubeMxProjectSettings(inspection.IocFile, inspection.ToolchainFile, configurePreset, buildType);
        var project = previous is null
            ? new ProjectManifest(1, inspection.Name, "", "", "", inspection.Device, "", ToolsetId, ToolsetVersion, CompilerId,
                ProjectKind.CubeMx, settings)
            : previous with
            {
                Name = inspection.Name,
                DeviceId = inspection.Device,
                CubeMx = settings
            };
        if (project.Kind != ProjectKind.CubeMx)
        {
            throw new StudioXException("CUBEMX_REFRESH", "不能将其他类型的 StudioX 工程替换为 CubeMX 工程。");
        }
        Validate(inspection.Directory, project);
        progress?.Report("保存 CubeMX 导入信息…");
        var path = PathBoundary.Resolve(inspection.Directory, ".studiox/project.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 只改选择过的字段，保留扩展字段、编译参数、烧录器和用户源文件。
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            string json;
            byte[]? original = null;
            if (previous is not null)
            {
                original = await BoundedFile.ReadAllBytesAsync(path, 1024 * 1024, "CUBEMX_SETTINGS", token);
                var offset = original is [0xef, 0xbb, 0xbf, ..] ? 3 : 0;
                var node = JsonNode.Parse(original.AsSpan(offset), new JsonNodeOptions { PropertyNameCaseInsensitive = true });
                if (node is not JsonObject manifest || manifest.Deserialize<ProjectManifest>(JsonStore.Options) != previous ||
                    manifest["cubeMx"] is not JsonObject cube)
                {
                    throw new StudioXException("CUBEMX_CHANGED", "导入预览后工程清单已变化，未覆盖原配置。");
                }
                if (previous == project)
                {
                    return previous;
                }
                manifest["name"] = project.Name;
                manifest["deviceId"] = project.DeviceId;
                cube["iocFile"] = settings.IocFile;
                cube["toolchainFile"] = settings.ToolchainFile;
                cube["configurePreset"] = settings.ConfigurePreset;
                cube["buildType"] = settings.BuildType;
                json = manifest.ToJsonString(JsonStore.Options);
            }
            else
            {
                json = JsonSerializer.Serialize(project, JsonStore.Options);
            }
            await File.WriteAllTextAsync(temporary, json, token);
            await EnsureCurrentAsync(directory, project, token);
            if (original is not null)
            {
                var current = await BoundedFile.ReadAllBytesAsync(path, 1024 * 1024, "CUBEMX_SETTINGS", token);
                if (!current.AsSpan().SequenceEqual(original))
                {
                    throw new StudioXException("CUBEMX_CHANGED", "工程清单在更新期间发生变化，未覆盖原配置。");
                }
                var receipt = PathBoundary.Resolve(directory, BuildReceipt.RelativePath);
                if (File.Exists(receipt))
                {
                    File.Delete(receipt);
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: previous is not null);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
        return project;
    }

    internal static void Validate(string directory, ProjectManifest project)
    {
        if (project.CubeMx is not { } settings || string.IsNullOrWhiteSpace(project.Name) || project.Name.Any(char.IsControl) ||
            settings.BuildType is not ("Debug" or "Release" or "RelWithDebInfo" or "MinSizeRel") ||
            settings.ConfigurePreset is { } preset && (string.IsNullOrWhiteSpace(preset) || preset.Any(char.IsControl)))
        {
            throw new StudioXException("CUBEMX_SETTINGS", "CubeMX 工程配置无效。");
        }
        PathBoundary.Resolve(directory, settings.IocFile);
        PathBoundary.Resolve(directory, settings.ToolchainFile);
        if (project.ToolsetId != ToolsetId || project.ToolsetVersion != ToolsetVersion || project.CompilerId != CompilerId)
        {
            throw new StudioXException("CUBEMX_TOOLSET", "CubeMX 工程需要此版本支持的内置 ARM GNU 开发环境组件。");
        }
    }
}
