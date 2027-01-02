namespace StudioX.Application.Health;

using StudioX.Application.CodeIntelligence;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>只读检查当前工程的明确配置；快速检查不遍历 SDK，不把入口存在当作内容校验。</summary>
public sealed partial class ProjectHealthService(ToolsetCatalog catalog, BuildService builds, Func<bool>? debugActive = null)
{
    public Task<ProjectHealthReport> InspectAsync(string? directory, bool deep = false, IProgress<string>? progress = null,
        CancellationToken token = default) => Task.Run(() => InspectCoreAsync(directory, deep, progress, token), token);

    private async Task<ProjectHealthReport> InspectCoreAsync(string? directory, bool deep, IProgress<string>? progress, CancellationToken token)
    {
        var checks = new List<HealthCheck>();
        if (string.IsNullOrWhiteSpace(directory))
        {
            checks.Add(new("HEALTH_NO_PROJECT", "选择需要检查的工程", HealthState.Information,
                "先打开工程，或使用“选择工程检查”。检查也能读取尚未成功打开的 StudioX 工程目录。", "project-open"));
            return new(null, "未选择工程", "未选择目标", DateTimeOffset.UtcNow, deep, false, checks);
        }
        string root;
        ProjectManifest project;
        try
        {
            root = Path.GetFullPath(directory);
            progress?.Report("核对工程清单…");
            project = await ProjectService.ReadForInspectionAsync(root, token);
            var source = project.Vendor?.StandaloneCMake == true ? "ARM CMake · CMakeLists.txt"
                : project.Vendor is { Generator: LegacyMdkService.Generator } mdk
                ? $"MDK 工程：{mdk.ConfigurationFile}\n目标：{mdk.TargetName}"
                : $"器件包：{project.PackId} / {project.PackVersion}\n模板：{project.TemplateId}";
            checks.Add(new("HEALTH_PROJECT", "工程身份与格式", HealthState.Passed,
                $"{project.Name} · {project.Kind} · {project.DeviceId}\n{source}", "project-open"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            checks.Add(Failure("HEALTH_PROJECT", "工程清单无法读取或不一致", "project-open", HealthAction.None, error));
            return new(directory, "无法读取工程", "无法读取", DateTimeOffset.UtcNow, deep, false, checks);
        }
        var capabilities = ProjectCapabilities.For(project);
        var native = capabilities.Build;
        checks.Add(new("HEALTH_PROJECT_SCOPE", "当前工程支持范围", HealthState.Information, capabilities.Scope, "build"));
        var target = project.Espressif is { } sdk ? $"{sdk.Framework} {sdk.SdkVersion} · target={sdk.Target}" : project.DeviceId;
        if (project.ToolsetId == Mx251Profile.ToolsetId)
        {
            await CheckAsync("HEALTH_MX251_ENTRY", "MX251 构建配置", "build", HealthAction.None, async () =>
            {
                using var config = System.Text.Json.JsonDocument.Parse(await ReadLimitedAsync(
                    PathBoundary.Resolve(root, Mx251Profile.ConfigurationFile), 1024 * 1024, token));
                if (!config.RootElement.TryGetProperty("target", out var item) || item.GetString() != Mx251SdkProfile.Target(project.DeviceId))
                {
                    throw new StudioXException("MX251_TARGET", "构建配置的目标必须与工程器件一致：" + Mx251SdkProfile.Target(project.DeviceId));
                }
                if (Mx251SdkProfile.Matches(project) && !File.Exists(Path.Combine(root, "CMakeLists.txt")))
                {
                    throw new StudioXException("MX251_CMAKE", "缺少 CMakeLists.txt。");
                }
                return "CMake 管理工程输入，Ninja 调用锁定的 MX251 组件；完整选项、源码与 ABI 检查在构建时执行。";
            });
            await CheckAsync("HEALTH_MX251_TOOLS", "锁定的 MX251 组件", "tool-environment", HealthAction.None, async () =>
            {
                catalog.RequireEnabled(project.ToolsetId, project.ToolsetVersion);
                var manifest = deep ? (await catalog.ResolveAsync(project.ToolsetId, project.ToolsetVersion, project.CompilerId, token, true)).Manifest
                    : await JsonStore.ReadAsync<ToolsetManifest>(PathBoundary.Resolve(catalog.RootDirectory,
                        project.ToolsetId + "/" + project.ToolsetVersion + "/toolset.json"), token);
                if (manifest.Id != project.ToolsetId || manifest.Version != project.ToolsetVersion || manifest.CompilerId != project.CompilerId ||
                    (!(manifest.Version == Mx251Profile.Version && manifest.CompilerId == Mx251Profile.CompilerId) &&
                     !Mx251SdkProfile.Matches(manifest.Version, manifest.CompilerId)) || manifest.Purpose != "mx251")
                {
                    throw new StudioXException("MX251_IDENTITY", "组件身份与锁定工程不匹配。");
                }
                return "独立工具组件，不使用系统 SDCC；构建前校验工具内容和工程锁。";
            });
            return Report();
        }
        if (project.Kind == ProjectKind.Pic)
        {
            await CheckAsync("HEALTH_PIC_ENTRY", "PIC C 源码入口", "build", HealthAction.None, () =>
            {
                var sourceRoot = PathBoundary.Resolve(root, "src");
                if (!Directory.Exists(sourceRoot) || !Directory.EnumerateFiles(sourceRoot, "*.c", SearchOption.AllDirectories).Any())
                {
                    throw new StudioXException("PIC_ENTRY", "src/ 下缺少 C 源码，请恢复入口或在 src/ 下组织 C 源码。");
                }
                if (!File.Exists(PathBoundary.Resolve(root, "CMakeLists.txt")))
                {
                    throw new StudioXException("PIC_CMAKE_REQUIRED", "旧版直接 XC8 工程已停止兼容，请创建 CMake + Ninja PIC 工程后导入源码。");
                }
                return Task.FromResult("CMake + Ninja 管理工程输入，XC8 编译链接。");
            });
            await CheckAsync("HEALTH_PIC_TOOLS", "XC8 4.00 / PIC16Fxxx DFP 1.9.176", "tool-environment", HealthAction.None, async () =>
            {
                catalog.RequireEnabled(project.ToolsetId, project.ToolsetVersion);
                var manifest = deep ? (await catalog.ResolveAsync(project.ToolsetId, project.ToolsetVersion, project.CompilerId, token, true)).Manifest
                    : await JsonStore.ReadAsync<ToolsetManifest>(PathBoundary.Resolve(catalog.RootDirectory,
                        project.ToolsetId + "/" + project.ToolsetVersion + "/toolset.json"), token);
                if (manifest.Id != project.ToolsetId || manifest.Version != project.ToolsetVersion || manifest.CompilerId != project.CompilerId ||
                    manifest.Purpose != "pic-xc8" || manifest.ComponentVersions?.GetValueOrDefault("PIC16Fxxx_DFP") != project.Pic!.DfpVersion)
                {
                    throw new StudioXException("PIC_TOOLS", "PIC 开发环境组件身份或 DFP 版本不一致。");
                }
                return "独立官方编译器；构建前按工程内容锁完整校验。";
            });
            if (project.DeviceId == "PIC16F877A")
            {
                await InspectToolsAsync(StudioX.Engine.Pic.PicDownloadSettings.ToolsetId, "6.20.0", StudioX.Engine.Pic.PicDownloadSettings.CompilerId, null, deep, checks, progress, token);
            }
            await InspectToolsAsync(StudioX.Engine.Pic.PicCMake.ToolsetId, StudioX.Engine.Pic.PicCMake.Version,
                StudioX.Engine.Pic.PicCMake.CompilerId, null, deep, checks, progress, token);
            return Report();
        }
        if (project.Kind == ProjectKind.Arduino)
        {
            await CheckAsync("HEALTH_ARDUINO_ENTRY", "Arduino sketch 入口", "build", HealthAction.None, () =>
            {
                if (!File.Exists(PathBoundary.Resolve(root, project.EntryFile!)))
                {
                    throw new StudioXException("ARDUINO_SKETCH", "缺少与工程同名的 .ino 入口。");
                }
                return Task.FromResult(project.EntryFile!);
            });
            await CheckAsync("HEALTH_ARDUINO_TOOLS", "固定 Arduino 开发环境", "build", HealthAction.None, async () =>
            {
                if (deep)
                {
                    _ = await catalog.ResolveAsync(project.ToolsetId, project.ToolsetVersion, project.CompilerId, token, true);
                }
                else
                {
                    catalog.RequireEnabled(project.ToolsetId, project.ToolsetVersion);
                    var manifest = await JsonStore.ReadAsync<ToolsetManifest>(PathBoundary.Resolve(catalog.RootDirectory,
                        project.ToolsetId + "/" + project.ToolsetVersion + "/toolset.json"), token);
                    if (manifest.Id != project.ToolsetId || manifest.Version != project.ToolsetVersion || manifest.Purpose != "arduino")
                    {
                        throw new StudioXException("ARDUINO_RUNTIME", "Arduino 工具组件身份不一致。");
                    }
                }
                return project.Arduino!.Platform.DisplayName + " / CLI 1.5.1；构建执行前完整校验工具和库。";
            });
            return Report();
        }
        if (project is { Kind: ProjectKind.Zephyr, Zephyr.FormatVersion: 2 })
        {
            await CheckAsync("HEALTH_ZEPHYR_FILES", "Zephyr 工程与板级配置", "build", HealthAction.None, () =>
            {
                foreach (var relative in new[] { "CMakeLists.txt", "prj.conf", project.EntryFile!, project.Zephyr.Devicetree! })
                {
                    if (!File.Exists(PathBoundary.Resolve(root, relative)))
                    {
                        throw new StudioXException("ZEPHYR_FILE", "缺少 Zephyr 工程文件：" + relative);
                    }
                }
                return Task.FromResult("准确 MCU、自定义板级 DTS 和框架版本已记录；外部接线仍需按实际 PCB 配置。");
            });
            await CheckAsync("HEALTH_ZEPHYR_TOOLS", "锁定的 Zephyr 开发组件", "build", HealthAction.None, async () =>
            {
                catalog.RequireEnabled(project.ToolsetId, project.ToolsetVersion);
                if (deep)
                {
                    _ = await catalog.ResolveAsync(project.ToolsetId, project.ToolsetVersion, project.CompilerId, token, true);
                }
                else
                {
                    var manifest = await JsonStore.ReadAsync<ToolsetManifest>(PathBoundary.Resolve(catalog.RootDirectory,
                        project.ToolsetId + "/" + project.ToolsetVersion + "/toolset.json"), token);
                    if (manifest.Id != project.ToolsetId || manifest.Version != project.ToolsetVersion || manifest.CompilerId != project.CompilerId ||
                        manifest.Host != "win-x64" || manifest.Purpose != "zephyr")
                    {
                        throw new StudioXException("ZEPHYR_RUNTIME", "Zephyr 开发组件身份不一致。");
                    }
                }
                return "框架、SDK 与 Python 由独立组件管理，构建前完整校验内容，不使用系统 PATH。";
            });
            try
            {
                var plan = await builds.PreviewConfigurationResetAsync(root, token);
                if (plan.Entries.Count > 0)

                {
                    checks.Add(new("HEALTH_ZEPHYR_CACHE", "Zephyr 增量构建", HealthState.Information,
                                            "已有增量构建记录。重建配置缓存会备份并移走此记录，下次编译将重新配置并完整构建。", "build", HealthAction.ResetCache));
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                checks.Add(Failure("HEALTH_ZEPHYR_CACHE", "无法检查 Zephyr 增量构建记录", "build-errors", HealthAction.None, error));
            }
            return Report();
        }
        if (!native)
        {
            checks.Add(new("HEALTH_BUILD_MODE", "当前工程的构建方式", HealthState.Information,
                project.Kind == ProjectKind.MicroPython ? "MicroPython 是脚本工程，不需要原生 GCC/CMake 编译；运行入口使用 MicroPython 面板。"
                    : "Zephyr 当前为实验工程支持，尚未开放本 IDE 的原生固件构建入口。", project.Kind == ProjectKind.MicroPython ? "micropython" : "build"));
            return Report();
        }
        if (project.CubeMx is { } cube)
        {
            await CheckAsync("HEALTH_CUBEMX", "CubeMX 器件与生成配置", "project-open", HealthAction.None, async () =>
            {
                var identity = await CubeMxImportService.EnsureCurrentAsync(root, project, token);
                if (identity.KeepUserCode != true)
                {
                    checks.Add(new("HEALTH_CUBEMX_KEEP", "CubeMX 用户代码保留选项", HealthState.Warning,
                        "未确认启用 Keep User Code。重新生成前请备份，在 CubeMX 中启用保留用户代码，并核对 USER CODE 标记。", "project-open"));
                }
                foreach (var file in new[] { cube.ToolchainFile, "cmake/stm32cubemx/CMakeLists.txt" })
                {
                    if (!File.Exists(PathBoundary.Resolve(root, file)))
                    {
                        throw new StudioXException("CUBEMX_LAYOUT", $"缺少 {file}。请在 CubeMX 选择 CMake 并完成代码生成。");
                    }
                }
                return $"{identity.IocFile} · {identity.Device} · " + CubeMxIdentity.DescribeTarget(identity.Device);
            });
        }
        // CubeMX 的 MDK 导出沿用用户代码保护，不要求项目包含 CubeMX 的 CMake 模板。
        if (ProjectConfigurationLauncher.IocFile(project) is not null)
        {
            var files = new ProjectFileService();
            try
            {
                if (files.FileExists(root, Editing.CubeMxSourceProtection.MainPath) &&
                    Editing.CubeMxSourceProtection.Warning(await files.ReadAsync(root, Editing.CubeMxSourceProtection.MainPath, token)) is { } warning)
                {
                    checks.Add(new("HEALTH_CUBEMX_LOOP", "CubeMX 主循环覆盖风险", HealthState.Warning, warning, "project-open"));
                }
            }
            catch (Exception error) when (error is StudioXException or IOException or UnauthorizedAccessException)
            {
                checks.Add(new("HEALTH_CUBEMX_LOOP", "无法核对 CubeMX 主循环", HealthState.Warning, error.Message, "project-open"));
            }
        }
        var vendor = project.Kind == ProjectKind.Vendor;
        await CheckAsync(vendor ? "HEALTH_VENDOR" : "HEALTH_CMAKE", "工程构建入口",
            vendor ? "project-open" : "project-layout", vendor ? HealthAction.None : HealthAction.CMake, async () =>
        {
            if (project.Kind == ProjectKind.Vendor)
            {
                if (!project.Vendor!.StandaloneCMake && ProjectConfigurationLauncher.IocFile(project) is not null)
                {
                    var (_, warning) = await VendorProjectService.ConfigurationForEditorAsync(root, project, token);
                    if (warning is not null)

                    {
                        checks.Add(new("HEALTH_CUBEMX_KEEP", "CubeMX 用户代码保留选项", HealthState.Warning, warning, "project-open"));
                    }
                }
                return await VendorProjectService.CheckAsync(root, project, token);
            }
            var cmake = PathBoundary.Resolve(root, "CMakeLists.txt");
            var text = await ReadLimitedAsync(cmake, 8 * 1024 * 1024, token);
            if (text.Length == 0)
            {
                throw new StudioXException("HEALTH_CMAKE_EMPTY", "根 CMakeLists.txt 为空，请保留现有工程并修复构建入口。");
            }
            if (project.Kind == ProjectKind.Pack)
            {
                var manifest = await JsonStore.ReadAsync<PackManifest>(PathBoundary.Resolve(root, "device/manifest.json"), token);
                if (manifest.Id != project.PackId || manifest.Version != project.PackVersion || !manifest.Devices.Any(device => device.Id == project.DeviceId))
                {
                    throw new StudioXException("HEALTH_DEVICE", "工程内的器件清单与锁定的器件包或目标不一致。");
                }
                if (project.Espressif is { } sdk && manifest.Devices.Single(device => device.Id == project.DeviceId).Espressif != new EspressifDeviceDefinition(sdk.Framework, sdk.Target, sdk.SdkVersion))
                {
                    throw new StudioXException("ESPRESSIF_PROJECT", "工程与器件清单的 SDK 或 target 不一致。");
                }
                if (project.Espressif is null)
                {
                    foreach (var file in new[] { "device/CMakeLists.txt", "device/platform.cmake" })
                    {
                        if (!File.Exists(PathBoundary.Resolve(root, file)))
                        {
                            throw new StudioXException("HEALTH_CMAKE_GENERATED", "缺少生成的构建入口：" + file);
                        }
                    }
                }
            }
            return "根 CMakeLists.txt 与当前工程的必要生成入口存在。此检查不执行 CMake，也不保证用户 CMake 语法正确。";
        });
        await CheckAsync("HEALTH_BUILD_SETTINGS", "编译参数", "build-settings", HealthAction.BuildSettings, async () =>
        {
            var settings = await ProjectBuildSettings.ReadAsync(root, token);
            settings.ValidateFor(project);
            return settings.Summary;
        });
        ResolvedToolset? primary = null;
        await CheckAsync("HEALTH_COMPONENT_REQUIREMENTS", "工程开发环境组件需求与内容锁", "tool-environment", HealthAction.Tools, async () =>
        {
            var needs = await ProjectDevelopmentComponents.ReadAsync(root, project, token);
            var pins = await ProjectDevelopmentComponents.ReadPinsAsync(root, needs, token);
            foreach (var need in needs)
            {
                var tools = await InspectToolsAsync(need.Id, need.Version, need.CompilerId,
                    need.Id == project.ToolsetId ? project.Espressif?.Target : null, deep, checks, progress, token);
                if (need.Id == project.ToolsetId)
                {
                    primary = tools;
                }
                if (tools is not null)
                {
                    try
                    {
                        ProjectDevelopmentComponents.CheckFingerprint(pins, need.Id, tools.Fingerprint);
                    }
                    catch (Exception error)
                    {
                        checks.Add(Failure("HEALTH_COMPONENT_LOCK", "开发环境组件内容锁：" + need.Id,
                        "tool-environment", HealthAction.Tools, error, need.Id, need.Version));
                    }
                }
            }
            return $"工程声明 {needs.Count} 个精确版本的开发环境组件。" + (File.Exists(PathBoundary.Resolve(root, DevelopmentComponentLock.RelativePath))
                ? "已读取内容锁；检查不改写锁定文件。" : "完整组件内容锁将在首次构建校验通过后建立。");
        });
        if (primary is not null)
        {
            await CheckAsync("HEALTH_TOOL_LOCK", "工程工具内容锁定", "tool-environment", HealthAction.Tools, async () =>
            {
                var path = PathBoundary.Resolve(root, ".studiox/toolchain.lock.json");
                if (!File.Exists(path))
                {
                    return "尚未生成工具内容锁；首次构建会建立。健康检查不创建或修改锁定文件。";
                }
                var locked = await JsonStore.ReadAsync<ToolchainLock>(path, token);
                if (locked.FormatVersion != 1 || locked.ToolsetId != project.ToolsetId || locked.ToolsetVersion != project.ToolsetVersion
                    || !primary.Fingerprint.Equals(locked.Fingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    throw new StudioXException("TOOLCHAIN_LOCK", "已安装工具清单与工程锁定指纹不同。请恢复相同版本、相同内容的开发环境组件；不要删除工程锁来绕过检查。");
                }
                return "工具 ID、版本和清单指纹与工程锁一致；文件内容完整性仍由构建或深度检查核验。";
            }, project.ToolsetId, project.ToolsetVersion);
            if (project.Espressif is not null)
            {
                await InspectSdkAsync(root, project, primary, checks, token);
            }
        }
        await InspectCacheAsync(root, project, primary, checks, token);
        if (project.Espressif is not null || project.Kind is ProjectKind.CubeMx or ProjectKind.Vendor)
        {
            var analysis = await AnalysisEnvironmentInspector.InspectAsync(root, project, primary, token, builds.UserDataDirectory);
            checks.AddRange(analysis.Issues.Select(issue => new HealthCheck(issue.Code, issue.Title, HealthState.Warning,
                issue.Detail + "\n实时分析暂停使用这份配置；实际构建仍由原生工具验证。", "build-errors",
                issue.NeedsToolRepair ? HealthAction.Tools : issue.NeedsCacheRepair ? HealthAction.ResetCache : HealthAction.Configure,
                issue.RawDiagnostic, project.ToolsetId, project.ToolsetVersion)));
            if (analysis.Issues.Count == 0)
            {
                checks.Add(new("HEALTH_ANALYSIS", "实时分析配置", HealthState.Information, analysis.Summary, "build",
                analysis.HasDatabase ? HealthAction.None : HealthAction.Configure));
            }
        }
        var ambient = ToolsetEnvironment.AmbientVariables.Where(name => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))).ToArray();
        if (ambient.Length > 0)
        {
            checks.Add(new("HEALTH_AMBIENT", "外部开发环境组件变量", HealthState.Information,
            "检测到变量名：" + string.Join(", ", ambient) + "。构建服务会隔离这些变量；不修改系统环境，也不在报告中导出变量值。", "tool-environment"));
        }
        checks.Add(new("HEALTH_SCOPE", "检查范围", HealthState.Information,
            "检查不编译固件、不执行用户 CMake、不连接设备。通过不代表固件、Python SDK 依赖或硬件运行已验收；实际构建仍执行完整校验。", "build"));
        return Report();

        ProjectHealthReport Report() => new(root, project.Name, target, DateTimeOffset.UtcNow, deep, native, checks.ToArray());
        async Task CheckAsync(string code, string title, string help, HealthAction action, Func<Task<string>> run, string? id = null, string? version = null)
        {
            progress?.Report(title + "…");
            try
            {
                checks.Add(new(code, title, HealthState.Passed, await run(), help, action, ToolsetId: id, ToolsetVersion: version));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                checks.Add(Failure(code, title, help, action, error, id, version));
            }
        }
    }

    public Task<ConfigurationCachePlan> PreviewCacheRepairAsync(string directory, CancellationToken token = default)
        => builds.PreviewConfigurationResetAsync(directory, token);
    public Task<string> RepairCacheAsync(ConfigurationCachePlan plan, CancellationToken token = default)
    {
        if (debugActive?.Invoke() == true)
        {
            throw new StudioXException("HEALTH_DEBUG_ACTIVE", "请先结束调试会话再修复配置缓存。");
        }
        return builds.ResetConfigurationCacheAsync(plan, token);
    }
    public Task ExportAsync(ProjectHealthReport report, string path, CancellationToken token = default) => JsonStore.WriteAsync(path, report, token);

    private static HealthCheck Failure(string code, string title, string help, HealthAction action, Exception error, string? id = null, string? version = null)
        => new(error is StudioXException studio ? studio.Code : code, title, HealthState.Error, error.Message,
            help, action, error.ToString(), id, version);
    private static Task<byte[]> ReadLimitedAsync(string path, long limit, CancellationToken token)
        => BoundedFile.ReadAllBytesAsync(path, limit, "HEALTH_FILE_SIZE", token);
}
