namespace StudioX.Engine.Debugging;

using System.Security.Cryptography;
using StudioX.Foundation;

internal static class DebugSourceStamp
{
    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".c", ".h", ".s", ".asm", ".cpp", ".cc", ".cxx", ".hpp", ".inc", ".ld", ".cmake", ".ioc"
    };

    // 不把构建日志、IDE 设置或 Git 元数据计入源码；覆盖工程内源文件、头文件和构建脚本。
    internal static Task<string> ComputeAsync(string root, CancellationToken token, IncrementalHash? cubeConfiguration = null)
        => Task.Run(() => ComputeCoreAsync(root, token, cubeConfiguration: cubeConfiguration), token);

    private static bool CubeMxConfiguration(string relative) =>
        Path.GetFileName(relative).Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) ||
        relative.Equals(".mxproject", StringComparison.OrdinalIgnoreCase) ||
        relative.EndsWith(".cmake", StringComparison.OrdinalIgnoreCase) ||
        relative.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
        relative.EndsWith(".ioc", StringComparison.OrdinalIgnoreCase) ||
        relative.EndsWith(".ld", StringComparison.OrdinalIgnoreCase);

    // 仅用于对比原工程与私有副本。实际下载凭据仍绑定本地配置记录的全部字节。
    internal static Task<string> ComputeEspressifMirrorAsync(string root, CancellationToken token)
        => Task.Run(() => ComputeCoreAsync(root, token, compareMirrors: true), token);

    private static async Task<string> ComputeCoreAsync(string root, CancellationToken token, bool compareMirrors = false,
        IncrementalHash? cubeConfiguration = null)
    {
        var projectPath = Path.Combine(root, ".studiox", "project.json");
        var project = File.Exists(projectPath) ? await ProjectService.ReadAsync(root, token) : null;
        var espressif = project?.Espressif is not null;
        var cubeMx = project?.Kind == ProjectKind.CubeMx;
        var allProjectInputs = espressif || project?.ToolsetId == Mx251Profile.ToolsetId;
        var files = new List<string>();
        string? moduleBase = null;
        if (project?.GraphicalConfiguration is { } graphical)
        {
            var configuration = PathBoundary.Resolve(root, graphical.Path);
            if (File.Exists(configuration))
            {
                files.Add(configuration);
            }
        }
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }
                if (entry is DirectoryInfo)
                {
                    var excluded = allProjectInputs
                        ? entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                            directory.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                            (entry.Name.Equals(".build", StringComparison.OrdinalIgnoreCase) || entry.Name.Equals(".studiox", StringComparison.OrdinalIgnoreCase))
                        : entry.Name is ".build" or ".git" or ".studiox" or "build" or "Build" or "Debug" or "Release" ||
                          cubeMx && entry.Name.StartsWith("cmake-build-", StringComparison.OrdinalIgnoreCase);
                    if (!excluded)
                    {
                        pending.Push(entry.FullName);
                    }
                }
                // IDF 可嵌入任意资源；MX251 的 CMake 可读取任意后缀配置。暂以保守全量签名避免漏掉真实输入。
                else if (allProjectInputs || entry.Name.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) ||
                    // .mxproject 记录 CubeMX 生成清单，预设可通过 include 引入任意命名的 JSON。
                    cubeMx && (entry.Name.Equals(".mxproject", StringComparison.OrdinalIgnoreCase) ||
                        entry.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                        !entry.Name.Equals("compile_commands.json", StringComparison.OrdinalIgnoreCase)) ||
                    entry.Name is "sdkconfig" or "dependencies.lock" or "idf_component.yml" or "idf_component.yaml" or Mx251Profile.ConfigurationFile ||
                    entry.Name.StartsWith("sdkconfig.defaults", StringComparison.Ordinal) ||
                    entry.Name.StartsWith("Kconfig", StringComparison.Ordinal) ||
                    SourceExtensions.Contains(entry.Extension))
                {
                    files.Add(entry.FullName);
                }
            }
        }
        var componentLock = PathBoundary.Resolve(root, DevelopmentComponentLock.RelativePath);
        if (File.Exists(componentLock) || project?.DevelopmentComponents is not null)
        {
            // 额外构建组件及声明变化也会改变二进制；旧工程尚无组件锁时维持原有凭据算法。
            foreach (var path in new[] { componentLock, PathBoundary.Resolve(root, "device/manifest.json") })
            {
                if (File.Exists(path))
                {
                    files.Add(path);
                }
            }
        }
        // 编译设置影响二进制；保存或外部编辑后不能把旧 ELF 当作当前工程的调试映像。
        var settings = Path.Combine(root, ProjectBuildSettings.RelativePath);
        if (File.Exists(settings))
        {
            files.Add(settings);
        }
        if (espressif)
        {
            var modulePath = Path.Combine(root, EspressifModuleSettings.RelativePath);
            if (File.Exists(modulePath))
            {
                files.Add(modulePath);
            }
            var module = await EspressifModuleConfiguration.ReadSettingsAsync(root, token);
            if (module.HasOverrides)
            {
                // 模块侧车和本次原生 SDK 使用的配置都影响二进制，不能因它们位于排除目录而漏掉。
                // IDF 的描述也会指向此文件。统一分隔符，避免 Windows 在首次同步时重复计入同一份配置。
                var config = PathBoundary.Resolve(root, EspressifModuleSettings.GeneratedConfigPath);
                if (File.Exists(config))
                {
                    files.Add(config);
                }
                var nativeBase = await EspressifModuleSdkConfig.ReadBaseAsync(root, token);
                if (nativeBase is not null)
                {
                    // 原生配置可以位于 IDE/构建目录；基础配置及其路径记录也须绑定已有下载凭据。
                    if (compareMirrors)
                    {
                        moduleBase = Path.GetRelativePath(root, nativeBase).Replace('\\', '/');
                    }
                    else
                    {
                        files.Add(PathBoundary.Resolve(root, EspressifModuleSdkConfig.BaseRelativePath));
                    }
                    files.Add(nativeBase);
                }
            }
            if (await EspressifModuleSdkConfig.ReadConfigurationPathAsync(root, token) is { } relative)
            {
                files.Add(PathBoundary.Resolve(root, relative));
            }
        }
        var stcIspPath = Path.Combine(root, StcIspSettings.RelativePath);
        StcIspSettings? stcIsp = File.Exists(stcIspPath) ? await StcIspSettings.ReadAsync(root, token) : null;
        var prefix = stcIsp is { ClockMode: not StcClockMode.Preserve }
            ? $"stc-clock\0{stcIsp.ClockMode}:{stcIsp.ClockFrequencyHz}\0" : null;
        if (moduleBase is not null)
        {
            prefix += $"esp-module-base\0{moduleBase}\0";
        }
        // 调试凭据按宿主绝对路径排序，不能改成其他后端的正斜杠相对路径顺序。
        var ordered = files.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)
            .Select(file => (Path.GetRelativePath(root, file).Replace('\\', '/'), file));
        return SourceFingerprint.Compute(ordered, token, cubeConfiguration, prefix, CubeMxConfiguration);
    }
}
