namespace StudioX.Engine.Zephyr;

using System.Security.Cryptography;
using System.Text;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>用锁定的 Zephyr、Python 和 SDK 构建项目自带的板级目标，不调用裸机后端或硬件工具。</summary>
public sealed class ZephyrBuildService(string userDataDirectory)
{
    public static void Invalidate(string root)
    {
        var published = PathBoundary.Resolve(root, ".build/zephyr");
        if (Directory.Exists(published))
        {
            foreach (var file in Directory.EnumerateFiles(published).Where(p => Path.GetExtension(p) is ".elf" or ".bin" or ".hex" or ".map"))
            {
                File.Delete(file);
            }
        }
        var commands = PathBoundary.Resolve(root, ".build/compile_commands.json");
        if (File.Exists(commands))
        {
            File.Delete(commands);
        }
    }

    public async Task<BuildReport> ExecuteAsync(string root, ProjectManifest project, ResolvedToolset tools,
        bool configureOnly, IProgress<string>? output, CancellationToken token)
    {
        if (project.Zephyr is not { FormatVersion: 2 } settings)
        {
            throw ZephyrProjectService.RuntimeUnavailable();
        }
        if (tools.Manifest.Purpose != "zephyr" || tools.Manifest.ComponentVersions?.GetValueOrDefault("zephyr") != settings.ZephyrVersion ||
            tools.Manifest.ComponentVersions?.GetValueOrDefault("sdk") != "1.0.1")
        {
            throw new StudioXException("ZEPHYR_RUNTIME", "开发组件的 Zephyr / SDK 身份与工程锁定版本不符。");
        }
        var zephyr = ZephyrNativePath.Resolve(tools.ResourceDirectory("zephyr"));
        var sdk = ZephyrNativePath.Resolve(tools.ResourceDirectory("sdk"));
        var pythonHome = ZephyrNativePath.Resolve(tools.ResourceDirectory("python"));
        var modules = new[] { "cmsis", "cmsis6", "halStm32" }.Select(role => ZephyrNativePath.Resolve(tools.ResourceDirectory(role))).ToArray();
        var profile = ZephyrDeviceCatalog.Require(project.DeviceId);
        foreach (var (relative, expected) in profile.Evidence)
        {
            await using var input = File.OpenRead(PathBoundary.Resolve(tools.ResourceDirectory("zephyr"), relative));
            if (!Convert.ToHexString(await SHA256.HashDataAsync(input, token)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new StudioXException("ZEPHYR_SOC_CHANGED", "Zephyr SoC 配置与模板核验记录不符：" + relative);
            }
        }

        var workspace = new ZephyrBuildWorkspace(userDataDirectory, root);
        using var lease = ToolUsageLease.Acquire(workspace.Owner, maintenance: true);
        Invalidate(root);
        var published = PathBoundary.Resolve(root, ".build/zephyr");
        Directory.CreateDirectory(published);
        var logPath = Path.Combine(published, "build.log");
        var log = new StringBuilder();
        // Windows 版 binutils 仍有传统路径长度约束；缩短目录并优先使用原生短路径。
        var cache = workspace.DirectoryPath;
        var source = workspace.Source;
        var build = workspace.Build;
        try
        {
            using var session = new CMakeBuildSession(userDataDirectory, cache, build, tools);
            var inputs = await ZephyrSourceSnapshot.CaptureAsync(root, token);
            var stamp = inputs.Stamp;
            var reuse = await workspace.PrepareAsync(inputs, project, tools, session.Ninja, token);
            var nativeSource = ZephyrNativePath.Resolve(source);
            var nativeBuild = ZephyrNativePath.Resolve(build);
            var compatibility = reuse ? ZephyrNativePath.Resolve(PathBoundary.Resolve(cache, "studiox-paths.cmake"))
                : await ZephyrCmakeCompatibility.WriteAsync(cache, token);
            string Display(string value) => value.Replace(nativeSource, root.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
                .Replace(source.Replace('\\', '/'), root.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
                .Replace(source, root, StringComparison.OrdinalIgnoreCase);
            var environment = ToolsetEnvironment.Create(tools);
            environment["PATH"] = string.Join(Path.PathSeparator, new[] { Path.GetDirectoryName(tools.Tool("cmake"))!, Path.GetDirectoryName(tools.Tool("ninja"))!,
                pythonHome, sdk + "/gnu/arm-zephyr-eabi/bin", Environment.GetFolderPath(Environment.SpecialFolder.System) }.Select(ZephyrNativePath.Resolve));
            environment["ZEPHYR_BASE"] = zephyr;
            environment["ZEPHYR_SDK_INSTALL_DIR"] = sdk;
            environment["ZEPHYR_TOOLCHAIN_VARIANT"] = "zephyr";
            environment["PYTHONHOME"] = pythonHome;
            environment["PYTHONPATH"] = zephyr + "/scripts";
            if (OperatingSystem.IsWindows())
            {
                // Kconfig 在正式写入前会先向 os.devnull 试写，触发全部符号的诊断。
                // 容器不能打开 Windows 全局 NUL。只将这一进程的预写重定向到临时构建区。
                // 已核验无链接的 SDK 源码使用同一绝对短路径记录依赖，避免 Python 为数千个
                // Kconfig 输入反复向上解析容器不可读的安装目录。其余路径和严格解析保持原样。
                var helper = Directory.CreateDirectory(Path.Combine(cache, "python-compat")).FullName;
                if (!reuse)
                {
                    await File.WriteAllTextAsync(Path.Combine(helper, "sitecustomize.py"), """
                    import os, sys
                    if (os.path.basename(sys.argv[0]) == "kconfig.py" and
                            "KCONFIG_BINARY_DIR" in os.environ and "srctree" in os.environ):
                        os.devnull = os.path.join(os.environ["KCONFIG_BINARY_DIR"], "studiox-discard.config")
                        _tree = os.path.normcase(os.path.abspath(os.environ["srctree"])) + os.sep
                        _resolve = os.path.realpath
                        def _sdk_path(path, *, strict=False):
                            if not strict and isinstance(path, str):
                                absolute = os.path.abspath(path)
                                if os.path.normcase(absolute).startswith(_tree):
                                    return absolute
                            return _resolve(path, strict=strict)
                        os.path.realpath = _sdk_path
                    """ + "\n", token);
                }
                environment["PYTHONPATH"] = ZephyrNativePath.Resolve(helper) + ";" + environment["PYTHONPATH"];
            }
            var removed = ToolsetEnvironment.AmbientVariables.Concat(new[] { "BOARD", "BOARD_ROOT", "CONF_FILE", "EXTRA_CONF_FILE", "DTC_OVERLAY_FILE",
                "EXTRA_DTC_OVERLAY_FILE", "ZEPHYR_MODULES", "ZEPHYR_EXTRA_MODULES", "ZEPHYR_BASE", "ZEPHYR_SDK_INSTALL_DIR",
                "ZEPHYR_TOOLCHAIN_VARIANT", "WEST_CONFIG_LOCAL", "SOC_ROOT", "ARCH_ROOT", "DTS_ROOT", "TOOLCHAIN_ROOT", "SHIELD", "SNIPPET" }).ToArray();
            async Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments)
            {
                var capture = new ToolOutput(text =>
                {
                    lock (log)
                    {
                        log.Append(text);
                    }
                    output?.Report(Display(text));
                });
                var result = await session.RunAsync(new(tools.Tool("cmake"), arguments, source, TimeSpan.FromMinutes(10),
                    environment, RemoveEnvironment: removed, Output: capture, StreamCompleteOutput: true)
                {
                    WriteDirectories = [build]
                }, token);
                return result;
            }
            output?.Report($"Zephyr {settings.ZephyrVersion} · {project.DeviceId} · 自定义板 {settings.BoardTarget}");
            var incremental = reuse && !configureOnly;
            if (incremental)
            {
                const string notice = "Zephyr 已校验上次构建图，使用 Ninja 增量编译。";
                log.AppendLine(notice);
                output?.Report(notice);
            }
            var result = incremental ? null : await RunAsync([.. ToolsetEnvironment.CMakeRegistryOptions, "-S", nativeSource, "-B", nativeBuild, "-G", "Ninja", "-DBOARD=" + settings.BoardTarget,
                "-DZEPHYR_BASE=" + zephyr, "-DZephyr_DIR=" + zephyr + "/share/zephyr-package/cmake",
                "-DCMAKE_FIND_USE_PACKAGE_REGISTRY=OFF", "-DCMAKE_FIND_USE_SYSTEM_PACKAGE_REGISTRY=OFF",
                "-DZEPHYR_MODULES=" + string.Join(';', modules), "-DZEPHYR_SDK_INSTALL_DIR=" + sdk,
                "-DZEPHYR_TOOLCHAIN_VARIANT=zephyr", "-DPython3_EXECUTABLE=" + pythonHome + "/python.exe",
                "-DPYTHON_EXECUTABLE=" + pythonHome + "/python.exe", "-DCMAKE_MAKE_PROGRAM=" + ZephyrNativePath.Resolve(tools.Tool("ninja")),
                "-DCMAKE_PROJECT_Zephyr-Kernel_INCLUDE=" + compatibility,
                "-DUSER_CACHE_DIR=" + nativeBuild + "/cache", "-DCMAKE_EXPORT_COMPILE_COMMANDS=ON"]);
            if (result is null || result.Success && !configureOnly)
            {
                result = await RunAsync(["--build", nativeBuild, "--parallel", BuildParallelism.CompileJobsArgument]);
            }
            session.Dispose();
            if (await ProjectService.ReadAsync(root, token) != project || stamp != await ZephyrSourceSnapshot.HashAsync(root, token))
            {
                throw new StudioXException("ZEPHYR_SOURCE_CHANGED", "构建期间工程或板级配置发生变化，未发布构建产物，请重新编译。");
            }
            var artifacts = new List<string>();
            (string Source, string ElfSha256)? evidence = null;
            if (result.Success)
            {
                var tree = await workspace.FingerprintAsync(token);
                await ZephyrAnalysisExporter.ExportAsync(root, source, build, token);
                foreach (var name in new[] { "zephyr.dts", ".config", "zephyr.elf", "zephyr.bin", "zephyr.hex", "zephyr.map" })
                {
                    if (configureOnly && name is not "zephyr.dts" and not ".config")
                    {
                        continue;
                    }
                    var from = Path.Combine(build, "zephyr", name);
                    if (File.Exists(from))
                    {
                        var to = Path.Combine(published, name);
                        File.Copy(from, to, true);
                        artifacts.Add(to);
                    }
                }
                if (!configureOnly)
                {
                    var elf = PathBoundary.Resolve(published, "zephyr.elf");
                    if (!artifacts.Contains(elf))

                    {
                        throw new StudioXException("ZEPHYR_ARTIFACT", "Zephyr 构建未生成 zephyr.elf，请检查原始构建日志。");
                    }
                    await using var input = File.OpenRead(elf);
                    evidence = (stamp, Convert.ToHexString(await SHA256.HashDataAsync(input, token)));
                }
                if (await ProjectService.ReadAsync(root, token) != project ||
                    stamp != await ZephyrSourceSnapshot.HashAsync(root, token) || stamp != await ZephyrSourceSnapshot.HashAsync(source, token))

                {
                    throw new StudioXException("ZEPHYR_SOURCE_CHANGED", "发布期间 Zephyr 工程或快照发生变化，请重新编译。");
                }
                await workspace.CommitAsync(tree, token);
            }
            var mappedLog = Display(log.ToString());
            return new(result.Success, mappedLog, artifacts, logPath, result.ExitCode, result.TimedOut)
            {
                ZephyrEvidence = evidence
            };
        }
        catch (Exception error)
        {
            Invalidate(root);
            log.AppendLine(error.ToString());
            throw;
        }
        finally
        {
            await File.WriteAllTextAsync(logPath, log.ToString(), CancellationToken.None);
        }
    }

    private sealed class ToolOutput(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
