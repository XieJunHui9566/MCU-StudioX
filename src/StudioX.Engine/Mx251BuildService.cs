namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

/// <summary>复用所选 SDK 或历史组件的构建入口；IDE 不复制编译器参数规则。</summary>
internal static class Mx251BuildService
{
    internal static void Invalidate(string root, bool internalOutputs = true)
    {
        if (internalOutputs)
        {
            Mx251BuildCache.Forget(root);
        }
        // 构建前置校验也可能失败；公共路径和内部 latest 都不得留下可误选的旧固件或成功凭据。
        foreach (var relative in new[] { BuildReceipt.RelativePath, BuildMemoryService.SnapshotPath, Mx251BuildStorage.Firmware,
            ".build/firmware.bin", ".build/mx251/latest/firmware.bin", ".build/mx251/latest/linked.partial.hex",
            ".build/mx251/latest/firmware.hex", ".build/mx251/latest/receipt.json" })
        {
            if (!internalOutputs && relative.StartsWith(".build/mx251/latest/", StringComparison.Ordinal))
            {
                continue;
            }
            var file = PathBoundary.Resolve(root, relative);
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    internal static async Task<BuildReport> ExecuteAsync(string root, string dataDirectory, ProjectManifest project, ResolvedToolset tools,
        IProgress<string>? output, CancellationToken token, ResolvedToolset? buildTools = null, bool configureOnly = false, string? outputLease = null,
        IProgress<string>? progress = null)
    {
        Mx251Profile.ValidateTools(tools);
        var qualified = Mx251SdkProfile.Matches(project);
        if (project.Kind != ProjectKind.Pack || (!qualified && project.DeviceId != "AI8051U-34K64") || project.Espressif is not null ||
            project.Logic is not null || project.PinMapping is not null || project.GraphicalConfiguration is not null)
        {
            throw new StudioXException("MX251_TARGET", "该组件需要与所选目标匹配的 MX251 器件工程。");
        }
        if ((await ProjectBuildSettings.ReadAsync(root, token)).HasOverrides)
        {
            throw new StudioXException("MX251_BUILD_SETTINGS", "MX251 参数请写入 mx251.json；不能忽略已有通用编译参数覆盖。");
        }
        var configuration = PathBoundary.Resolve(root, Mx251Profile.ConfigurationFile);
        if (!File.Exists(configuration))
        {
            throw new StudioXException("MX251_CONFIGURATION", "缺少 mx251.json。请使用配套器件模板创建工程。");
        }
        var sourceStamp = await DebugSourceStamp.ComputeAsync(root, token);
        if (qualified)
        {
            using var config = JsonDocument.Parse(await File.ReadAllTextAsync(configuration, token));
            if (config.RootElement.GetProperty("target").GetString() != Mx251SdkProfile.Target(project.DeviceId))
            {
                throw new StudioXException("MX251_TARGET", "工程器件与 MX251 目标配置不一致。");
            }
            if (!Mx251CMake.Enabled(root))
            {
                throw new StudioXException("MX251_CMAKE", "MX251 当前组件需要 CMakeLists.txt 管理工程输入。");
            }
        }
        else
        {
            await Mx251ClockConfiguration.ReadAsync(root, token);
        }
        var run = qualified ? PathBoundary.Resolve(root, ".build/mx251/latest") : Mx251BuildStorage.Prepare(root, download: false);
        var logPath = PathBoundary.Resolve(root, ".build/studiox-build.log");
        Directory.CreateDirectory(Path.GetDirectoryName(run)!);
        var log = new StringBuilder("MX251：锁定构建入口，输出 " + run + Environment.NewLine);
        var environment = ToolsetEnvironment.Create(tools);
        if (qualified)
        {
            environment[Mx251OutputLease.EnvironmentKey] = outputLease ?? throw new StudioXException("MX251_BUSY", "缺少输出租约。");
        }
        environment["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
        environment["POWERSHELL_UPDATECHECK"] = "Off";
        environment["PSModulePath"] = Path.Combine(Path.GetDirectoryName(tools.Tool("pwsh"))!, "Modules");
        var firmware = Path.Combine(run, "firmware.hex");
        var published = false;
        string? inputKey = null;
        var reused = false;
        using var verifiedTools = qualified && tools.VerifiedFiles is not null ? new Mx251VerifiedTools(root, tools) : null;
        if (verifiedTools is not null)
        {
            environment[Mx251VerifiedTools.EnvironmentKey] = verifiedTools.Path;
        }
        try
        {
            // 新组件自带独立入口；IDE 只传路径与生命周期租约，不覆盖工具链内部规则。
            var support = qualified ? Path.GetDirectoryName(tools.Tool("build251"))! : await Mx251CMake.WriteSupportAsync(root, token);
            ProcessResult result;
            var build = PathBoundary.Resolve(root, ".build");
            if (Mx251CMake.Enabled(root))
            {
                if (buildTools is null || (qualified ? buildTools.Manifest.Purpose != "cmake-build" : buildTools.Manifest.Version != Mx251CMake.Version))
                {
                    throw new StudioXException("MX251_CMAKE_TOOLS", "此工程需要显式锁定的 CMake + Ninja 构建组件，请检查工程开发环境组件声明。");
                }
                // MX251 的脚本和编译器来自另一个锁定组件。仅在配置和构建期间开放两套工具的只读访问。
                using var module = qualified && OperatingSystem.IsWindows() ? SandboxModule.Open(dataDirectory, tools) : null;
                using var session = new CMakeBuildSession(dataDirectory, root, build, buildTools, tools)
                {
                    SupportFiles = module?.Files ?? []
                };
                progress?.Report("配置 MX251 工程");
                var configure = Mx251CMake.Configure(root, support, tools, buildTools, environment, output, project);
                if (module != null)
                {
                    // IDE 每次先显式配置并核对全部输入。首次探测系统时自动生成的 RERUN_CMAKE
                    // 自依赖下一次就会消失，令原本相同的构建图误判成修改过的编译命令。
                    var arguments = configure.Arguments.Select(arg =>
                        arg.StartsWith("-DMX251_PROJECT_MODULE=", StringComparison.Ordinal)
                            ? "-DMX251_PROJECT_MODULE=" + module.Files[0] : arg).ToList();
                    // 只在新建缓存时给出初始值，后续不覆盖已保存的设置。
                    if (!File.Exists(PathBoundary.Resolve(build, "mx251-cmake/CMakeCache.txt")))

                    {
                        arguments.Add("-DCMAKE_SUPPRESS_REGENERATION=ON");
                    }
                    configure = configure with
                    {
                        Arguments = arguments
                    };
                }
                var configured = await session.RunAsync(configure, token);
                log.AppendLine(configured.StandardOutput);
                log.AppendLine(configured.StandardError);
                if (!configured.Success || configureOnly)
                {
                    return new(configured.Success, log.ToString(), [], logPath, configured.ExitCode, configured.TimedOut);
                }
                if (qualified)
                {
                    progress?.Report("检查 MX251 构建输入");
                    inputKey = await Mx251BuildCache.InputsAsync(root, project, sourceStamp, tools, buildTools, environment, token);
                    reused = await Mx251BuildCache.TryReuseAsync(root, inputKey, token);
                }
                progress?.Report(reused ? "工程未变化，复用本次启动的构建产物" : "编译 MX251 固件");
                result = reused ? new ProcessResult(0, "MX251: inputs unchanged; reusing completed build.\n", "", false, false)
                    : await session.RunAsync(new(buildTools.Tool("cmake"),
                        ["--build", PathBoundary.Resolve(root, ".build/mx251-cmake"), "--target", "firmware"],
                        root, TimeSpan.FromMinutes(15), environment, RemoveEnvironment: ToolsetEnvironment.AmbientVariables,
                        Output: output, ContainProcessTree: qualified)
                    {
                        WriteDirectories = [build]
                    }, token);
            }
            else
            {
                if (configureOnly)
                {
                    throw new StudioXException("MX251_CMAKE", "旧工程尚无 CMakeLists.txt，请先迁移工程配置。");
                }
                progress?.Report("编译 MX251 固件");
                var script = Path.Combine(support, "Build.ps1");
                // 旧 JSON 入口自行创建 latest。只开放其父目录写入，构建脚本与工程输入保持只读。
                var destination = Path.GetDirectoryName(run)!;
                var request = new ProcessRequest(tools.Tool("pwsh"), ["-NoLogo", "-NoProfile", "-NonInteractive", "-File", script,
                    "-Project", configuration, "-ToolchainRoot", tools.ResourceDirectory("sdcc"), "-ProfileRoot", tools.ResourceDirectory("profile"),
                    "-OutputDirectory", run], root, TimeSpan.FromMinutes(15), environment, RemoveEnvironment: ToolsetEnvironment.AmbientVariables,
                    Output: output)
                {
                    WriteDirectories = [destination]
                };
                if (OperatingSystem.IsWindows())
                {
                    using var sandbox = new WindowsBuildSandbox(request.Executable, script, root, destination, [tools.RootDirectory], [], token);
                    result = await sandbox.RunAsync(request, token);
                }
                else
                {
                    result = await new ProcessRunner().RunAsync(request, token);
                }
            }
            log.AppendLine(result.StandardOutput);
            log.AppendLine(result.StandardError);
            // 原入口为每个进程保存原始诊断；同时汇入 IDE 输出，让用户可直接定位第一个编译错误。
            if (!reused && Directory.Exists(run))
            {
                foreach (var file in Directory.EnumerateFiles(run, "*.log").Order(StringComparer.Ordinal))
                {
                    var text = await File.ReadAllTextAsync(file, token);
                    if (text.Length == 0)
                    {
                        continue;
                    }
                    var diagnostic = Path.GetFileName(file) + Environment.NewLine + text;
                    log.AppendLine(diagnostic);
                    // 实时进度已经显示过；结束时不回放旧阶段覆盖当前进度。
                    if (Path.GetFileName(file) == "build.stdout.log")
                    {
                        continue;
                    }
                    output?.Report(diagnostic);
                }
            }
            if (!result.Success)
            {
                return new(false, log.ToString(), [], logPath, result.ExitCode, result.TimedOut);
            }
            progress?.Report("检查 MX251 构建产物");
            Mx251NakedDiagnostics.Validate(run);
            using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(run, "receipt.json"), token));
            using var image = File.OpenRead(firmware);
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(image, token));
            if (receipt.RootElement.GetProperty("status").GetString() != "complete" ||
                !digest.Equals(receipt.RootElement.GetProperty("firmwareSha256").GetString(), StringComparison.OrdinalIgnoreCase))
            {
                throw new StudioXException("MX251_ARTIFACT", "MX251 入口未发布完整且匹配凭据的固件。");
            }
            if (qualified)
            {
                using var binary = File.OpenRead(Path.Combine(run, "firmware.bin"));
                var binaryRecord = receipt.RootElement.GetProperty("binary");
                if (binaryRecord.GetProperty("file").GetString() != "firmware.bin" ||
                    binary.Length != binaryRecord.GetProperty("length").GetInt64() ||
                    !Convert.ToHexString(await SHA256.HashDataAsync(binary, token)).Equals(binaryRecord.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new StudioXException("MX251_ARTIFACT", "BIN 与本次构建凭据不一致。");
                }
            }
            if (project != await ProjectService.ReadAsync(root, token) || sourceStamp != await DebugSourceStamp.ComputeAsync(root, token))
            {
                throw new StudioXException("MX251_SOURCE_CHANGED", "构建期间源码或配置发生变化，本次固件不作为当前工程的成功产物发布。");
            }
            await BuildReceipt.WriteAsync(root, project, tools.Fingerprint, [firmware], token, sourceStamp,
                [Path.Combine(run, "linked.partial.map"), Path.Combine(run, "linked.partial.mem"), Path.Combine(run, "receipt.json")]);
            var publicFirmware = PathBoundary.Resolve(root, Mx251BuildStorage.Firmware);
            File.Copy(firmware, publicFirmware, overwrite: true);
            if (qualified)
            {
                File.Copy(Path.Combine(run, "firmware.bin"), PathBoundary.Resolve(root, ".build/firmware.bin"), overwrite: true);
            }
            if (inputKey is not null && !reused)
            {
                await Mx251BuildCache.RememberAsync(root, inputKey, token);
            }
            published = true;
            var message = "固件输出：" + publicFirmware;
            log.AppendLine(message);
            output?.Report(message);
            log.AppendLine("编译成功；硬件未连接。原始命令、诊断、启动/栈检查与固件哈希已保存。");
            return new(true, log.ToString(), [firmware, publicFirmware, .. qualified ? new[] { PathBoundary.Resolve(root, ".build/firmware.bin") } : Array.Empty<string>(), Path.Combine(run, "linked.partial.map"), Path.Combine(run, "receipt.json")], logPath, result.ExitCode);
        }
        catch (Exception error)
        {
            log.AppendLine(error.Message);
            throw;
        }
        finally
        {
            if (!published)
            {
                Invalidate(root);
            }
            await File.WriteAllTextAsync(logPath, log.ToString(), CancellationToken.None);
        }
    }

    // 旧 SDK 的 BuildLatest 在清理固定输出前逐层枚举到卷根。容器仅能读取工程内部，
    // 工程根及以上由 WindowsBuildSandbox.CheckParents 验证。保留 SDK 对工程内部和输出的全部检查。
    private sealed class SandboxModule(List<FileStream> files) : IDisposable
    {
        internal string[] Files { get; } = files.Select(stream => stream.Name).ToArray();
        public void Dispose()
        {
            foreach (var stream in files)
            {
                stream.Dispose();
            }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        internal static SandboxModule? Open(string data, ResolvedToolset tools)
        {
            var entry = Mx251SdkProfile.Module(tools);
            var source = ReadVerified(entry);
            // 新 SDK 先从发行模块读取优化默认值。保持两个 CMake 文件的原字节和相对目录结构。
            byte[]? release = null;
            if (Encoding.UTF8.GetString(source).Contains("include(\"${CMAKE_CURRENT_LIST_DIR}/qualified/Project.cmake\")", StringComparison.Ordinal))
            {
                release = source;
                entry = Path.Combine(Path.GetDirectoryName(entry)!, "qualified", "Project.cmake");
                source = ReadVerified(entry);
            }
            if (!Encoding.UTF8.GetString(source).Contains("\"${CMAKE_CURRENT_FUNCTION_LIST_DIR}/BuildLatest.ps1\"", StringComparison.Ordinal))

            {
                return null;
            }
            var original = Encoding.UTF8.GetString(ReadVerified(Path.Combine(Path.GetDirectoryName(entry)!, "BuildLatest.ps1")));
            const string step = "  $probe=Split-Path -Parent $probe";
            const string check = """
                function Check-Ancestors([string]$Path) {
                 $probe=$Path
                 while($probe) {
                  if(Test-Path -LiteralPath $probe) {
                   if((Get-Item -LiteralPath $probe -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Output path traverses a reparse point: $probe"}
                  }
                  $probe=Split-Path -Parent $probe
                 }
                }
                """;
            var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var known = check.ReplaceLineEndings(newline);
            if (!original.Contains(known, StringComparison.Ordinal) ||
                !original.Contains("$projectRoot=Split-Path -Parent $projectPath", StringComparison.Ordinal))
            {
                return null;
            }
            var bounded = known.Replace(step, "  if($probe -eq $projectRoot){break}" + newline + step, StringComparison.Ordinal);
            var adapted = Encoding.UTF8.GetBytes(original.Replace(known, bounded, StringComparison.Ordinal));
            // 路径随实际内容变化，与 CMake 缓存和 MX251 输入指纹保持一致。
            var key = Convert.ToHexString(SHA256.HashData([.. release ?? [], .. source, .. adapted]));
            var relative = "build-engines/mx251-" + key[..24] + "/";
            for (var parent = new DirectoryInfo(data); parent is not null; parent = parent.Parent)

            {
                if (parent.Exists && parent.Attributes.HasFlag(FileAttributes.ReparsePoint))

                {
                    throw new StudioXException("PATH_LINK", "构建模块目录不可位于链接下。");
                }
            }
            var prefix = release is null ? "" : "qualified/";
            Directory.CreateDirectory(PathBoundary.Resolve(data, (relative + prefix).TrimEnd('/')));
            var files = new List<FileStream>();
            try
            {
                if (release != null)
                {
                    files.Add(Hold("Release.cmake", release));
                }
                files.Add(Hold(prefix + "Project.cmake", source));
                files.Add(Hold(prefix + "BuildLatest.ps1", adapted));
                return new SandboxModule(files);
            }
            catch
            {
                foreach (var stream in files)
                {
                    stream.Dispose();
                }
                throw;
            }

            byte[] ReadVerified(string path)
            {
                var name = Path.GetRelativePath(tools.RootDirectory, path).Replace('\\', '/');
                var bytes = File.ReadAllBytes(PathBoundary.Resolve(tools.RootDirectory, name));
                if (!tools.Manifest.Sha256.TryGetValue(name, out var expected) ||
                    !Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))

                {
                    throw new StudioXException("TOOL_HASH", "MX251 构建模块校验失败：" + name);
                }
                return bytes;
            }

            FileStream Hold(string name, byte[] bytes)
            {
                var path = PathBoundary.Resolve(data, relative + name);
                if (!File.Exists(path))
                {
                    var temp = path + "." + Guid.NewGuid().ToString("N");
                    try
                    {
                        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))

                        {
                            output.Write(bytes);
                        }
                        try
                        {
                            File.Move(temp, path);
                        }
                        catch (IOException) when (File.Exists(path))
                        { /* 并行发布的副本仍需校验。 */
                        }
                    }
                    finally
                    {
                        File.Delete(temp);
                    }
                }
                var stream = File.OpenRead(PathBoundary.Resolve(data, relative + name));
                try
                {
                    WindowsFileIdentity.RequireSingleLink(stream.SafeFileHandle, path);
                    if (stream.Length != bytes.Length || !SHA256.HashData(stream).AsSpan().SequenceEqual(SHA256.HashData(bytes)))

                    {
                        throw new StudioXException("TOOL_HASH", "MX251 构建模块副本校验失败：" + path);
                    }
                    return stream;
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }
        }
    }
}
