namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudioX.Foundation;

public sealed partial class BuildService
{
    internal bool CompareAllAg32Layouts
    {
        get; init;
    }

    private async Task<BuildReport> ExecuteNativeAsync(string root, ProjectManifest project, bool configureOnly,
        IProgress<string>? progress, CancellationToken cancellationToken, IProgress<string>? output,
        Hdl.Ag32LayoutVerification? verification, bool forEditor)
    {
        if (!configureOnly)
        {
            var memorySnapshot = PathBoundary.Resolve(root, BuildMemoryService.SnapshotPath);
            if (File.Exists(memorySnapshot))
            {
                File.Delete(memorySnapshot);
            }
        }
        // 失败、取消或仅配置都不能留下可下载的旧构建凭据。
        var receiptPath = PathBoundary.Resolve(root, BuildReceipt.RelativePath);
        var previousEsp = project.Espressif is null ? null : EspressifBuildReuse.Take(root, receiptPath, configureOnly);
        var py32 = Py32PackTarget.Supports(project);
        var relinkPy32 = false;
        try
        {
            relinkPy32 = py32 && !configureOnly &&
                !await Py32PackTarget.CanReuseLinkAsync(root, project, receiptPath, cancellationToken);
        }
        finally
        {
            if (File.Exists(receiptPath))
            {
                File.Delete(receiptPath);
            }
        }
        if (project.Logic is not null)
        {
            Hdl.Ag32NativeBuildService.Invalidate(root);
        }
        if (!configureOnly && project.PinMapping is not null && project.Logic is null)
        {
            Ag32PinMappingBuildService.Invalidate(root);
        }
        var mcuOnly = !configureOnly && await ProjectService.IsBlankAg32RtosAsync(root, project, cancellationToken);
        if (!configureOnly && !mcuOnly && (project.PinMapping is not null || project.Logic is not null))
        {
            progress?.Report("检查 AG32 许可与引脚配置…");
            try
            {
                await new Ag32PinMappingBuildService(catalog, ag32MappingLicenseDirectory)
                    .ValidateBuildInputsAsync(root, project, cancellationToken);
            }
            catch (Exception cause) when (cause is StudioXException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                // 缺失或损坏的输入也必须覆盖旧日志。保留底层诊断，不把取消当成输入错误。
                var error = cause as StudioXException ??
                    new StudioXException("AG32_BUILD_INPUT", "读取 AG32 构建输入失败：" + cause.Message, cause);
                var failedLog = PathBoundary.Resolve(root, ".build/studiox-build.log");
                Directory.CreateDirectory(Path.GetDirectoryName(failedLog)!);
                await File.WriteAllTextAsync(failedLog, "[AG32 构建前检查] " + error.Code + ": " + error.Message + Environment.NewLine,
                    CancellationToken.None);
                if (cause is not StudioXException)
                {
                    throw error;
                }
                throw;
            }
        }
        using var components = await PrepareComponentsAsync(root, project, progress, cancellationToken);
        var tools = components.Tools.Single(t => t.Manifest.Id == project.ToolsetId);
        await new Ag32SystemGenerationService(catalog).PrepareAsync(root, project, cancellationToken);
        // IDF 在配置后对实际编译输入取指纹，私有副本另有同步前后核验。避免在公共入口再读一遍全部源码。
        if (project.Espressif is not null)
        {
            var espSettings = await ProjectBuildSettings.ReadAsync(root, cancellationToken);
            espSettings.ValidateFor(project);
            return await new EspressifBuildBackend(UserDataDirectory).ExecuteAsync(root, project, tools, espSettings, configureOnly,
                progress, output, cancellationToken, previousEsp);
        }
        var cubeMx = project.Kind == ProjectKind.CubeMx;
        var vendor = project.Kind == ProjectKind.Vendor;
        var standalone = project.Vendor?.StandaloneCMake == true;
        var imported = cubeMx || vendor;
        using var configuration = imported ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var editorInputs = cubeMx && forEditor && configureOnly ? new CubeMxEditorInputs() : null;
        var sourceStamp = await Debugging.DebugSourceStamp.ComputeAsync(root, cancellationToken, configuration, editorInputs);
        if (cubeMx)
        {
            await CubeMxImportService.EnsureCurrentAsync(root, project, cancellationToken);
        }
        var settings = await ProjectBuildSettings.ReadAsync(root, cancellationToken);
        settings.ValidateFor(project);
        var editorCache = editorInputs?.Capture(root, UserDataDirectory, sourceStamp, tools, cancellationToken);
        if (editorCache != null && await editorCache.MatchesAsync(cancellationToken) &&
            project == await ProjectService.ReadAsync(root, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(true, "CubeMX 工程输入和编译数据库未变化，已复用代码提示配置。", []);
        }
        var sdcc = project.ToolsetId == "stc.sdcc";
        var stcRom = await StcCodeRomLimit.ReadAsync(root, project, cancellationToken);
        stcRom?.Validate(settings.CodeRomSizeBytes);
        var stcRam = await StcRamLimits.ReadAsync(root, project, cancellationToken);
        stcRam?.Validate(settings.IdataSizeBytes, settings.XdataSizeBytes, settings.Mon51Profile);
        var stcIsp = sdcc ? await StcIspSettings.ReadAsync(root, cancellationToken) : null;
        var graphicalClock = sdcc ? await ProjectClocks.ReadAsync(root, cancellationToken) : null;
        graphicalClock?.RequireReady();
        if (graphicalClock is { Managed: true } && settings.Mon51Profile)
        {
            throw new StudioXException("PROJECT_CLOCK_MON51", "当前托管时钟模板仅支持普通裸机应用；Mon51 时钟共存尚未验收。");
        }
        int? stcClockHz = graphicalClock is { Managed: true } ? graphicalClock.SystemFrequencyHz : stcIsp is { ClockMode: not StcClockMode.Preserve, ClockFrequencyHz: { } hz }
            ? hz : null;
        using var workspace = vendor || cubeMx && CubeMxBuildWorkspace.RequiresMirror(root)
            ? await CubeMxBuildWorkspace.CreateAsync(userDataDirectory, root, sourceStamp, progress, cancellationToken, vendor, standalone)
            : null;
        var executionRoot = workspace?.DirectoryPath ?? root;
        var build = Path.Combine(executionRoot, ".build");
        Directory.CreateDirectory(build);
        if (workspace is not null && output is not null)
        {
            output = workspace.MapOutput(output);
        }
        var log = new StringBuilder();
        log.AppendLine("工程编译参数：" + settings.SummaryFor(project));
        if (mcuOnly)
        {
            const string notice = "AG32 尚未配置引脚或外设，本次仅编译 MCU 固件。下载前请按实际接线配置映射并重新编译。";
            log.AppendLine(notice);
            output?.Report(notice + Environment.NewLine);
        }
        if (sdcc)
        {
            log.AppendLine("STC 编译时钟宏：" + (stcClockHz is { } compiledHz ? $"STUDIOX_CLOCK_HZ={compiledHz}UL" : "未指定"));
        }
        var logPath = Path.Combine(root, ".build", "studiox-build.log");
        var cacheIdentityPath = Path.Combine(build, "studiox-runtime.json");
        string[] cubeExecutables = [];
        async Task<BuildReport> CompleteAsync(ProcessResult result, string[] artifacts)
        {
            if (result.Success && !configureOnly && project.Logic is not null)
            {
                var native = new Hdl.Ag32NativeBuildService(catalog, ag32MappingLicenseDirectory)
                {
                    CompareAllLayouts = CompareAllAg32Layouts || verification != null,
                    Verification = verification
                };
                var logic = await native.BuildAsync(root, progress, cancellationToken, output);
                log.AppendLine(logic.Log);
                if (!logic.Success)
                {
                    await File.WriteAllTextAsync(logPath, log.ToString(), cancellationToken);
                    return logic with
                    {
                        Log = log.ToString(),
                        LogPath = logPath
                    };
                }
                artifacts = artifacts.Concat(logic.Artifacts).ToArray();
            }
            if (result.Success && !configureOnly && !mcuOnly && project.PinMapping is not null && project.Logic is null)
            {
                var mapping = await new Ag32PinMappingBuildService(catalog, ag32MappingLicenseDirectory).BuildAsync(root, progress, cancellationToken, output);
                log.AppendLine(mapping.Log);
                if (!mapping.Success)
                {
                    await File.WriteAllTextAsync(logPath, log.ToString(), cancellationToken);
                    return new(false, log.ToString(), [], logPath, mapping.ExitCode, mapping.TimedOut);
                }
                artifacts = artifacts.Concat(mapping.Artifacts).ToArray();
            }
            var published = true;
            if (workspace is not null)
            {
                log = new StringBuilder(workspace.Display(log.ToString()));
                if (result.Success)
                {
                    try
                    {
                        published = await workspace.TryPublishAsync(artifacts, sourceStamp, project, cancellationToken);
                        artifacts = artifacts.Select(workspace.OriginalArtifact).ToArray();
                        cubeExecutables = cubeExecutables.Select(workspace.OriginalArtifact).ToArray();
                    }
                    catch (Exception error)
                    {
                        File.Delete(cacheIdentityPath);
                        log.AppendLine("构建结果发布失败：" + workspace.Display(error.ToString()));
                        await File.WriteAllTextAsync(logPath, log.ToString(), CancellationToken.None);
                        throw;
                    }
                }
            }
            var checkInputs = result.Success && (!configureOnly || imported);
            var completedInputs = editorCache == null ? null : new CubeMxEditorInputs();
            var unchanged = !checkInputs || published && sourceStamp == await Debugging.DebugSourceStamp.ComputeAsync(
                root, cancellationToken, editorInputs: completedInputs);
            if (result.Success && mcuOnly && (!unchanged || !await ProjectService.IsBlankAg32RtosAsync(root, project, cancellationToken)))
            {
                log.AppendLine("编译期间工程输入发生变化，请重新编译。");
                await File.WriteAllTextAsync(logPath, log.ToString(), cancellationToken);
                return new(false, log.ToString(), [], logPath);
            }
            if (result.Success && imported && (!unchanged || project != await ProjectService.ReadAsync(root, cancellationToken)))
            {
                File.Delete(cacheIdentityPath);
                log.AppendLine("配置或编译期间工程输入发生变化，已撤销本次结果。请等待代码生成结束后重新编译。");
                await File.WriteAllTextAsync(logPath, log.ToString(), cancellationToken);
                return new(false, log.ToString(), [], logPath);
            }
            var report = new BuildReport(result.Success, "", artifacts, logPath, result.ExitCode, result.TimedOut);
            log.AppendLine(configureOnly ? $"CMake 配置{(result.Success ? "成功" : "失败")}，退出代码：{result.ExitCode}" : report.Summary);
            await File.WriteAllTextAsync(logPath, log.ToString(), cancellationToken);
            if (result.Success && !configureOnly)
            {
                if (verification != null && !unchanged)

                {
                    throw new StudioXException("AG32_VERIFY_STALE", "联合编译期间工程输入发生变化，请重新验证。");
                }
                // PY32 容量组不能用平面 BIN 判断实际装载地址。绑定 ELF 和同次链接的应用窗口。
                var image = sdcc ? "firmware.hex" : py32 ? "firmware.elf" : "firmware.bin";
                await BuildReceipt.WriteAsync(root, project, tools.Fingerprint,
                    imported ? cubeExecutables : [Path.Combine(build, image)], cancellationToken,
                    unchanged ? sourceStamp : null, py32 ? [Path.Combine(build, "firmware.map")] : null);
            }
            if (result.Success && editorCache != null &&
                editorCache == completedInputs!.Capture(root, UserDataDirectory, sourceStamp, tools, cancellationToken))
            {
                await editorCache.RememberAsync(executionRoot, cancellationToken);
            }
            return report with
            {
                Log = log.ToString()
            };
        }
        // 不使用用户 PATH 发现工具；只为编译器的子程序提供本开发环境组件和系统目录。
        var environment = ToolsetEnvironment.Create(tools);
        string CmakePath(string path) => path.Replace('\\', '/');
        var sourceDirectory = executionRoot;
        GraphicalSourcesPlan? userSources = null;
        if (imported && GraphicalSources.Supports(project) &&
            await GraphicalSources.ReadAsync(executionRoot, cancellationToken) is { Enabled: true } managed)
        {
            userSources = GraphicalSources.Scan(executionRoot, project, managed, cancellationToken);
            log.AppendLine($"用户源码目录 · {userSources.Sources.Length} 个候选编译单元 · {userSources.IncludeDirectories.Length} 个头文件目录 · {managed.Definitions.Length} 个宏");
            if (userSources.MissingDirectories.Length > 0)

            {
                log.AppendLine("待创建的用户目录：" + string.Join("、", userSources.MissingDirectories));
            }
        }
        bool vendorCpp = false;
        if (standalone)
        {
            var plan = await VendorProjectService.EnsureCurrentAsync(executionRoot, project, cancellationToken);
            log.AppendLine($"独立 ARM CMake · {project.DeviceId} · CMakeLists.txt · 装载区 0x{plan.FlashOrigin:X8} + 0x{plan.FlashBytes:X}，数据区 0x{plan.RamOrigin:X8} + 0x{plan.RamBytes:X}。");
            if (LegacyMdkHardware.Restriction(project.DeviceId, plan) is { } reason)

            {
                log.AppendLine($"仅构建，{reason}");
            }
            await CMakeFileApi.QueryAsync(build, cancellationToken);
        }
        else if (vendor)
        {
            var plan = await VendorProjectService.EnsureCurrentAsync(executionRoot, project, cancellationToken);
            if (plan.ExportCMake)

            {
                throw new StudioXException("MDK_OUTPUT", "旧版 MDK 工程尚未转换，请使用「打开工程」重新选择工程根目录。");
            }
            if (userSources != null)
            {
                plan = GraphicalSourcesBuild.MergeVendor(plan, userSources);
            }
            vendorCpp = plan.UsesCpp;
            sourceDirectory = await VendorCMake.PrepareAsync(build, plan, settings, cancellationToken);
            log.AppendLine($"{project.Vendor!.Generator} · {project.DeviceId} · {plan.Sources.Length} 个编译单元 · {plan.LinkerScript}");
        }
        List<string> configure = [.. ToolsetEnvironment.CMakeRegistryOptions, "-S", sourceDirectory, "-B", build, "-G", "Ninja", "-DCMAKE_EXPORT_COMPILE_COMMANDS=ON",
            "-DCMAKE_MAKE_PROGRAM=" + CmakePath(tools.Tool("ninja"))];
        if (!sdcc)
        {
            configure.Add("-DCMAKE_OBJCOPY=" + CmakePath(tools.Tool("objcopy")));
        }
        if (project.CubeMx is { } cube)
        {
            if (cube.ConfigurePreset is { } preset)
            {
                configure.InsertRange(0, ["--preset", preset]);
            }
            else
            {
                configure.Add("-DCMAKE_BUILD_TYPE=" + cube.BuildType);
            }
            configure.Add("-DCMAKE_TOOLCHAIN_FILE=" + CmakePath(PathBoundary.Resolve(executionRoot, cube.ToolchainFile)));
            // CubeMX 开发环境组件通过隔离 PATH 选择编译器，File API 再核对其归属。
            // 重复 -D 编译器路径会因 Windows 路径大小写不同触发 CMake 清缓存，丢失交叉编译配置。
            await CMakeFileApi.QueryAsync(build, cancellationToken, trackInputs: editorCache != null);
        }
        else if (vendor)
        {
            configure.AddRange(["-DCMAKE_SYSTEM_NAME=Generic", "-DCMAKE_TRY_COMPILE_TARGET_TYPE=STATIC_LIBRARY",
                "-DCMAKE_C_COMPILER=" + CmakePath(tools.Tool("gcc")), "-DCMAKE_ASM_COMPILER=" + CmakePath(tools.Tool("gcc"))]);
            if (standalone)

            {
                configure.AddRange(["-DSTUDIOX_MANAGED_BUILD=ON", "-DSX_OPTIMIZATION=" + settings.OptimizationFlag,
                    "-DSX_DEBUG=" + settings.DebugFlag]);
            }
            if (vendorCpp || standalone)
            {
                configure.Add("-DCMAKE_CXX_COMPILER=" + CmakePath(tools.Tool("gxx")));
            }
            cubeExecutables = [Path.Combine(build, "firmware.elf")];
        }
        else if (sdcc)
        {
            configure.AddRange(["-DCMAKE_BUILD_TYPE=", "-DCMAKE_C_COMPILER=" + CmakePath(tools.Tool("sdcc")),
            "-DCMAKE_AR=" + CmakePath(tools.Tool("sdar"))]);
        }
        else
        {
            configure.AddRange(["-DCMAKE_BUILD_TYPE=Debug", "-DCMAKE_C_COMPILER=" + CmakePath(tools.Tool("gcc")),
            "-DCMAKE_CXX_COMPILER=" + CmakePath(tools.Tool("gxx")), "-DCMAKE_ASM_COMPILER=" + CmakePath(tools.Tool("gcc"))]);
        }
        // 预设删去的缓存变量不会随普通 CMake 配置消失。只在生成配置变化时重建，普通源码编辑仍走增量编译。
        using var session = new CMakeBuildSession(UserDataDirectory, executionRoot, build, tools);
        var previous = File.Exists(cacheIdentityPath) ? await JsonStore.ReadAsync<BuildCacheIdentity>(cacheIdentityPath, cancellationToken) : null;
        var identity = new BuildCacheIdentity(executionRoot, tools.RootDirectory, tools.Fingerprint, project.CubeMx,
            ConfigurationVersion: sdcc ? 3 : standalone ? 5 : vendor ? 4 : cubeMx ? 1 : 0, BuildSettings: settings,
            StcClockConfiguration: graphicalClock is { Managed: true } ? $"graphical:{graphicalClock.ConfigurationSha256}" : stcIsp is null || stcIsp.ClockMode == StcClockMode.Preserve
                ? null : $"{stcIsp.ClockMode}:{stcIsp.ClockFrequencyHz}",
            CubeMxConfiguration: configuration is null ? null : Convert.ToHexString(configuration.GetHashAndReset()),
            CubeMxGenerationUtc: imported ? previous?.CubeMxGenerationUtc : null,
            BuildEngine: OperatingSystem.IsWindows() ? session.Ninja : null);
        var hasCache = File.Exists(Path.Combine(build, "CMakeCache.txt"));
        if (previous != identity || imported && (identity.CubeMxGenerationUtc is null || !hasCache))
        {
            if (hasCache)
            {
                const string message = "构建配置已变化或上次配置未完成，正在重建 CMake 缓存…";
                progress?.Report(message);
                log.AppendLine(message);
            }
            configure.Add("--fresh");
            if (imported)
            {
                // --fresh 不清理子目录的 HAL 对象。丢弃 Ninja 依赖缓存可让它重新编译保留旧日期的库文件，
                // 不执行会连带删除用户自定义输出的 clean 目标。
                File.Delete(PathBoundary.Resolve(executionRoot, ".build/.ninja_deps"));
                identity = identity with
                {
                    CubeMxGenerationUtc = DateTime.UtcNow
                };
            }
        }
        foreach (var role in new[] { "ar", "ranlib" })
        {
            if (tools.Manifest.Executables.ContainsKey(role))
            {
                configure.Add("-DCMAKE_" + role.ToUpperInvariant() + "=" + CmakePath(tools.Tool(role)));
            }
        }
        if (standalone && userSources != null || !vendor && (settings.HasOverrides || stcClockHz is not null || workspace is not null || userSources != null))
        {
            configure.AddRange(["-C", await settings.PrepareCMakeAsync(build, project, cancellationToken, stcClockHz,
                graphicalClock is { Managed: true } ? graphicalClock.SystemDivider : null, mapDebugPaths: workspace is not null && !standalone,
                userSources: userSources)]);
        }
        ProcessResult? buildResult = null;
        foreach (var (phase, arguments) in new[] { ("配置 CMake", configure.ToArray()), ("编译固件", new[] { "--build", build, "--parallel", BuildParallelism.CompileJobsArgument }) })
        {
            progress?.Report(phase);
            if (relinkPy32 && phase == "编译固件")
            {
                // 仅失效 IDE 管理的链接输出，保留所有可复用的目标文件。
                File.Delete(PathBoundary.Resolve(root, Py32PackTarget.Executable));
                File.Delete(PathBoundary.Resolve(root, Py32PackTarget.LinkMap));
            }
            // 仅成功配置可以复用缓存；失败、取消和 File API 校验失败都需要重新配置。
            if (phase == "配置 CMake" && File.Exists(cacheIdentityPath))
            {
                File.Delete(cacheIdentityPath);
            }
            var result = await session.RunAsync(new ProcessRequest(tools.Tool("cmake"), arguments, executionRoot, TimeSpan.FromMinutes(5), environment,
                RemoveEnvironment: ToolsetEnvironment.AmbientVariables, Output: output)
            {
                WriteDirectories = [build]
            }, cancellationToken);
            if (phase == "编译固件" || configureOnly || !result.Success)

            {
                session.Dispose();
            }
            log.AppendLine($"[{phase}] exit={result.ExitCode}, timeout={result.TimedOut}, truncated={result.OutputTruncated}");
            log.AppendLine(result.StandardOutput).AppendLine(result.StandardError);
            if (standalone && phase == "编译固件" &&
                LegacyMdkLibrary.LinkAdvice(result.StandardOutput, result.StandardError) is { } libraryAdvice)
            {
                log.AppendLine(libraryAdvice);
                output?.Report(libraryAdvice);
            }
            if (!result.Success)
            {
                if (project.Vendor?.TargetName != null &&
                    (result.StandardOutput.Contains("cmsis_gcc.h: No such file", StringComparison.OrdinalIgnoreCase) ||
                     result.StandardError.Contains("cmsis_gcc.h: No such file", StringComparison.OrdinalIgnoreCase)))
                {
                    const string advice = "该 MDK 工程缺少 GCC 版 CMSIS 头文件。请从相同版本的原厂 CMSIS Core 补齐 cmsis_gcc.h，核对工程内的包含目录后重新编译。";
                    log.AppendLine(advice);
                    output?.Report(advice);
                }
                return await CompleteAsync(result, []);
            }
            if (phase == "编译固件")
            {
                buildResult = result;
            }
            if (phase == "配置 CMake")
            {
                try
                {
                    await settings.VerifyCommandsAsync(build, project, cancellationToken, stcClockHz,
                        graphicalClock is { Managed: true } ? graphicalClock.SystemDivider : null);
                    if (sdcc)
                    {
                        await SdccBuildOptions.VerifyCommandsAsync(build, settings, stcRam!, tools, environment, cancellationToken);
                    }
                    if (standalone)
                    {
                        var executables = await CMakeFileApi.ExecutablesAsync(build, tools, cancellationToken,
                            Stm32DownloadCatalog.FindProfile(project.DeviceId), userSources, project.Vendor!.CMakeTarget);
                        if (executables.Length != 1 || !HostPlatform.PathComparer.Equals(executables[0], cubeExecutables[0]))

                        {
                            throw new StudioXException("MDK_OUTPUT", "独立 ARM 工程需要在构建目录生成唯一的 firmware.elf，用于下载和调试。请检查根 CMakeLists.txt。");
                        }
                    }
                    else if (cubeMx)
                    {
                        cubeExecutables = await CMakeFileApi.ExecutablesAsync(build, tools, cancellationToken,
                            Stm32DownloadCatalog.FindProfile(project.DeviceId), userSources);
                    }
                    if (userSources != null)

                    {
                        await GraphicalSourcesBuild.VerifyAsync(executionRoot, userSources, vendor, cancellationToken);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.AppendLine(ex.Message);
                    await File.WriteAllTextAsync(logPath, log.ToString(), cancellationToken);
                    throw;
                }
                await JsonStore.WriteAsync(cacheIdentityPath, identity, cancellationToken);
                if (configureOnly)
                {
                    return await CompleteAsync(result, []);
                }
            }
        }
        var binutils = new OfflineBinutils(tools, build, environment, output);
        if (imported)
        {
            // --fresh 不删除目标目录中的旧 ELF 或自定义 POST_BUILD 输出。保留其文件，但不将旧配置的映像交给下载器。
            bool Current(string path) => File.Exists(path) && File.GetLastWriteTimeUtc(path) >= identity.CubeMxGenerationUtc;
            var importedArtifacts = new List<string>();
            foreach (var elf in cubeExecutables)
            {
                if (!Current(elf))
                {
                    var error = new StudioXException("BUILD_ARTIFACT", "当前配置未生成固件，请检查 CMake 默认构建目标：" + elf);
                    log.AppendLine(error.Message);
                    await File.WriteAllTextAsync(logPath, log.ToString(), cancellationToken);
                    throw error;
                }
                importedArtifacts.Add(elf);
                foreach (var (format, extension) in new[] { ("binary", ".bin"), ("ihex", ".hex") })
                {
                    var artifact = Path.ChangeExtension(elf, extension);
                    if (artifact.Equals(elf, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new StudioXException("BUILD_ARTIFACT", "固件目标扩展名与转换产物冲突。");
                    }
                    // 用户的 POST_BUILD 可能对映像做填充或签名，已有输出必须保留。
                    if (!vendor && Current(artifact))
                    {
                        importedArtifacts.Add(artifact);
                        continue;
                    }
                    if (!vendor)

                    {
                        artifact = PathBoundary.Resolve(build, "studiox-artifacts/" + Path.GetRelativePath(build, artifact).Replace('\\', '/'));
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(artifact)!);
                    var conversion = await binutils.ConvertAsync(elf, artifact, format, cancellationToken);
                    log.AppendLine("[转换固件] " + artifact).AppendLine(conversion.StandardOutput).AppendLine(conversion.StandardError);
                    if (!conversion.Success)
                    {
                        return await CompleteAsync(conversion, []);
                    }
                    importedArtifacts.Add(artifact);
                }
                var map = Path.ChangeExtension(elf, ".map");
                if (Current(map))
                {
                    importedArtifacts.Add(map);
                }
            }
            var importedSize = await binutils.SizeAsync(cubeExecutables, build, cancellationToken);
            log.AppendLine("[固件大小]").AppendLine(importedSize.StandardOutput).AppendLine(importedSize.StandardError);
            return await CompleteAsync(importedSize, importedArtifacts.ToArray());
        }
        if (sdcc)
        {
            var required = new[] { "firmware.ihx", "firmware.hex", "firmware.map" }.Select(p => Path.Combine(build, p)).ToArray();
            if (required.Any(p => !File.Exists(p)))
            {
                throw new StudioXException("BUILD_ARTIFACT", "SDCC 报告成功，但 Intel HEX 或映射文件缺失。");
            }
            await stcRom!.VerifyBuildAsync(build, settings.Mon51Profile ? Math.Min(settings.CodeRomSizeBytes ?? 0xdbfd, 0xdbfd) : settings.CodeRomSizeBytes, cancellationToken);
            await stcRam!.VerifyBuildAsync(build, settings, cancellationToken);
            if (settings.DebugInfo == CompilerDebugInfo.Standard && !File.Exists(Path.Combine(build, "firmware.cdb")))
            {
                throw new StudioXException("BUILD_ARTIFACT", "SDCC --debug 构建缺少链接后的 firmware.cdb。");
            }
            var sdccArtifacts = required.Concat(new[] { Path.Combine(build, "firmware.mem"), Path.Combine(build, "firmware.cdb") }.Where(File.Exists)).ToArray();
            return await CompleteAsync(buildResult!, sdccArtifacts);
        }
        var artifacts = new[] { "firmware.elf", "firmware.bin", "firmware.hex", "firmware.map" }.Select(p => Path.Combine(build, p)).ToArray();
        if (artifacts.Any(p => !File.Exists(p)))
        {
            throw new StudioXException("BUILD_ARTIFACT", "工具报告成功，但部分固件文件缺失。");
        }
        var size = await binutils.SizeAsync([artifacts[0]], root, cancellationToken);
        log.AppendLine("[固件大小]").AppendLine(size.StandardOutput).AppendLine(size.StandardError);
        return await CompleteAsync(size, artifacts);
    }
}
