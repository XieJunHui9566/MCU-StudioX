namespace StudioX.Engine.Hdl;

using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>将用户逻辑、VE 与时序约束快照交给内置原生工具，生成独立的 FPGA 镜像。</summary>
public sealed partial class Ag32NativeBuildService(ToolsetCatalog catalog, string? licenseDirectory = null)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    internal bool CompareAllLayouts
    {
        get; init;
    }
    internal Ag32LayoutVerification? Verification
    {
        get; init;
    }

    // 即使只有一个外设，LOCAL_INT 也要从逻辑寄存器跨到固定的 RV32 端点。
    internal static bool HighEffort(Ag32SoftIp[] ips) =>
        ips.Any(p => p.IsSerial || p.IsExpandedBank || p.Map is { Interrupt: >= 0 }) ||
        ips.SelectMany(p => p.WordIndices).Skip(1).Any();

    public Task<BuildReport> BuildAsync(string projectDirectory, IProgress<string>? progress = null,
        CancellationToken token = default, IProgress<string>? output = null) =>
        Task.Run(() => BuildCoreAsync(Path.GetFullPath(projectDirectory), progress, output, token), token);

    private async Task<BuildReport> BuildCoreAsync(string root, IProgress<string>? progress, IProgress<string>? output, CancellationToken token)
    {
        using var storage = ProjectBuildStorage.Acquire(root, "ag32-logic");
        var gate = Gates.GetOrAdd(root, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, token))
        {
            throw new StudioXException("AG32_LOGIC_BUSY", "自定义逻辑正在构建。");
        }
        var run = PathBoundary.Resolve(root, ".build/ag32-logic/latest");
        var logPath = Path.Combine(run, "build.log");
        var log = new StringBuilder();
        var licensing = new Ag32PinMappingBuildService(catalog, licenseDirectory);
        string? privateRuntime = null;
        var prepared = false;
        try
        {
            Invalidate(root);
            _ = storage.Prepare("ag32-logic");
            prepared = true;
            var project = await HdlSchematicInputs.RequireProjectAsync(root, token);
            await RequireDeviceAsync(root, project, token);
            var settings = await ReadSettingsAsync(root, token);
            ValidateSettings(root, settings);
            await licensing.ValidateLicenseAsync(token);
            var mapping = project.PinMapping!;
            var logicTools = project.Logic!;
            var tools = await catalog.ResolveAsync(mapping.ToolsetId, mapping.ToolsetVersion, mapping.CompilerId, token, progress: progress);
            var native = await catalog.ResolveAsync(logicTools.ToolsetId, logicTools.ToolsetVersion, logicTools.CompilerId, token, progress: progress);
            var toolLock = new ToolchainLock(1, logicTools.ToolsetId, logicTools.ToolsetVersion, native.Fingerprint);
            var lockPath = PathBoundary.Resolve(root, ToolLockPath);
            if (File.Exists(lockPath))
            {
                var previous = await JsonStore.ReadAsync<ToolchainLock>(lockPath, token);
                // 旧版将映射与综合两项指纹串在同一锁中；两项都吻合时才转换为单组件锁。
                if (previous != toolLock && previous != toolLock with
                {
                    Fingerprint = tools.Fingerprint + ":" + native.Fingerprint
                })
                {
                    throw new StudioXException("TOOLCHAIN_LOCK", "自定义逻辑工具与工程锁定不一致。");
                }
            }
            await JsonStore.WriteAsync(lockPath, toolLock, token);
            var source = Path.Combine(run, "source");
            Directory.CreateDirectory(source);
            var hashes = await HdlSchematicInputs.SnapshotAsync(root, source, settings.Inputs, token);
            foreach (var relative in settings.SdcFiles.Prepend("logic/pins.ve").Append(Ag32NativeBuildSettings.RelativePath).Append(ToolLockPath))
            {
                var original = PathBoundary.Resolve(root, relative);
                hashes[relative] = File.Exists(original) ? await HashAsync(original, token) : "";
                if (File.Exists(original))
                {
                    var destination = PathBoundary.Resolve(source, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(original, destination, true);
                }
            }
            var veSource = await File.ReadAllBytesAsync(Path.Combine(source, "logic/pins.ve"), token);
            var managedVe = Ag32CustomPinPorts.IsManaged(veSource);
            var ipDesign = Ag32SoftIpDesign.Read(veSource);
            var top = await File.ReadAllTextAsync(Path.Combine(source, "logic/user_logic.v"), token);
            Ag32SoftIpGenerator.CheckDeclarations(Ag32SoftIpGenerator.Strip(top, ipDesign, out var busStore), ipDesign);
            if (!managedVe && Ag32Interconnect.HasLinks(veSource))

            {
                throw new StudioXException("AG32_INTERCONNECT", "片内互联缺少 Verilog 管理标记，请检查 pins.ve。");
            }
            Ag32InterconnectLink[] links = [];
            var logic = await Ag32CustomPinPorts.ReadAsync(catalog, tools, root, settings, token, native, readExternalPins: managedVe);
            decimal? storeMhz = null;
            if (busStore && (!managedVe || !logic.SystemPorts.Contains("bus_clock")))

            {
                throw Ag32SoftIpDesign.Error("M9K 缺少受管 bus_clock 输入。请恢复系统端口或在轻量 IP 中勾选“寄存器组不使用 BRAM”。");
            }
            Dictionary<string, string> aliases = [];
            if (managedVe)
            {
                Ag32PinPlanService.RequireCompatibleLogic(veSource);
                var pins = await Ag32PinPlanCatalog.ReadAsync(tools, project.Logic!.TargetDevice,
                    Ag32DeviceCatalog.Require(project.DeviceId).PinCount, root, token);
                var managed = pins.WithVerilog(logic.Ports);
                var document = new Ag32PinPlanDocument(veSource, custom: true);
                if (!document.CanEdit)

                {
                    throw new StudioXException("AG32_VERILOG_PORTS", string.Join("\n", document.Diagnostics));
                }
                managed.Validate(document.Assignments, document.Clocks);
                Ag32SoftIpDesign.RequirePins(ipDesign, document);
                if (busStore)
                {
                    storeMhz = document.Clocks.BusMhz;
                }
                if (Ag32Interconnect.HasLinks(veSource))
                {
                    var plan = Ag32Interconnect.Inspect(veSource, managed.Functions);
                    links = plan.Links;
                    Ag32Interconnect.Validate(plan, links, managed.Functions, document.Assignments, logic.Ports);
                }
                aliases = logic.Aliases(document.Assignments);
            }
            await File.WriteAllBytesAsync(Path.Combine(run, "pins.ve"), Ag32CustomPinPorts.ConverterSource(veSource, aliases), token);
            var environment = ToolsetEnvironment.Create(tools);
            await RunAsync(tools.Tool("python"), ["-I", "-B", tools.Tool("converter"), "-d", project.Logic!.TargetDevice,
                "-s", "-m", "user_logic.v", "-c", "pins.hx", "pins.ve", "pins.v", "-x", "pins.vex"], "VE 接口生成", environment);

            await logic.ReconnectAsync(Path.Combine(run, "pins.v"), Path.Combine(run, "user_logic.v"), aliases, links, token);
            File.Delete(Path.Combine(run, "user_logic.v")); // 仅清理厂商生成的模板，实际源位于 source/logic。
            if (managedVe)
            {
                await Ag32LocalInterruptRouting.ApplyAsync(run, veSource, token, "pins.v");
                await File.WriteAllBytesAsync(Path.Combine(run, "pins.ve"), veSource, token);
            }
            var includes = HdlSchematicInputs.PrepareIncludes(source, settings.Inputs, hashes.Keys.Where(key => key != Ag32NativeBuildSettings.RelativePath), token);
            const string mappingPhase = "Verilog 原生综合";
            progress?.Report(mappingPhase + "…");
            var preserveRegisters = ipDesign.Any(p => p.NeedsRegisteredPaths);
            await RecordAsync(mappingPhase, await YosysRunner.MapAsync(native, tools, run, settings, includes.Count, output, token,
                preserveRegisters: preserveRegisters));
            await Ag32PinMappingClockVerification.CreateSdcAsync(run, token, native: settings, ips: ipDesign);
            await Ag32GpioElectrical.CreateAsync(run, veSource, token);
            foreach (var file in settings.SdcFiles)
            {
                await File.AppendAllTextAsync(Path.Combine(run, "studiox-clocks.sdc"), "\n" + await File.ReadAllTextAsync(PathBoundary.Resolve(source, file), token), token);
            }
            privateRuntime = await licensing.PreparePrivateRuntimeAsync(tools, token);
            environment["ALTA_HOME"] = privateRuntime.Replace('\\', '/');
            var highEffort = HighEffort(ipDesign);
            // 混挂工程每个种子只运行一次，连同厂商内部的重试一起关闭。
            var singlePass = CompareAllLayouts || storeMhz > 0 && ipDesign.Any(p => p.IsSerial);
            async Task<Ag32NativeTiming> RouteAsync(int? seed)
            {
                var route = Ag32NativeScripts.PlaceAndRoute(highEffort, seed, singlePass);
                await File.WriteAllTextAsync(Path.Combine(run, "route.tcl"), route, token);
                await RunAsync(tools.Tool("supra"), ["-L", "supra.log", "-X", "set DEVICE " + project.Logic.TargetDevice, "-F", "route.tcl"],
                    seed is null ? "布局布线与位流" : $"布局布线与位流（种子 {seed}）", environment);
                // Supra 某些失败仍返回 0；检查完整厂商日志，不能只依赖进程退出码或截断输出。
                var diagnostic = await File.ReadAllTextAsync(Path.Combine(run, "supra.log"), token);
                if (Regex.IsMatch(diagnostic, @"(?im)^\s*(Error:|Fatal:|Warn: IO .*not assigned)"))

                {
                    throw new StudioXException("AG32_LOGIC_ROUTE", "厂商报告错误或未分配 IO，拒绝产生下载凭据。日志：" + logPath);
                }
                if (Ag32NativeTiming.ResourceSummary(diagnostic) is { } resources)
                {
                    log.AppendLine(resources);
                    output?.Report(resources + Environment.NewLine);
                }
                var result = await Ag32NativeTiming.ReadAsync(run, diagnostic, preserveRegisters || Verification != null, token, storeMhz);
                Verification?.Record(seed, result, diagnostic);
                return result;
            }
            // 小字数的串行混挂同样会碰到 RV32 反馈和状态清除的长路径。
            var timing = await Ag32RouteSelection.RunAsync(run, preserveRegisters || CompareAllLayouts, highEffort,
                RouteAsync, message =>
                {
                    log.AppendLine(message);
                    output?.Report(message + Environment.NewLine);
                }, token, CompareAllLayouts);
            Verification?.Select(timing);
            await Ag32GpioElectrical.VerifyAsync(run, veSource, await File.ReadAllTextAsync(Path.Combine(run, "pins.vex"), token),
                await File.ReadAllTextAsync(Path.Combine(run, "pins_routed.v"), token), token);
            var image = Path.Combine(run, "pins.bin");
            if (!File.Exists(image) || new FileInfo(image).Length is <= 0 or > 102400)
            {
                throw new StudioXException("AG32_LOGIC_IMAGE", "位流为空或超过 100 KiB 保留逻辑区。");
            }
            log.AppendLine(timing.Summary);
            output?.Report(timing.Summary + Environment.NewLine);
            if (ipDesign.Length != 0 && timing.Critical.Length != 0 && timing.Setup >= 0 && timing.Hold >= 0)
            {
                var path = "片内逻辑最小余量路径 · " + timing.Critical;
                log.AppendLine(path);
                output?.Report(path + Environment.NewLine);
            }
            if ((await File.ReadAllTextAsync(Path.Combine(run, "studiox-clocks.sdc"), token))
                .Contains("# Internal pad-register propagation only.", StringComparison.Ordinal))
            {
                const string note = "封装脚与寄存器间仅检查片内传播预算，外部器件的建立和保持时间需由工程 SDC 定义。";
                log.AppendLine(note);
                output?.Report(note + Environment.NewLine);
            }
            timing.RequirePassing(run, preserveRegisters);
            foreach (var (relative, expected) in hashes)
            {
                var file = PathBoundary.Resolve(root, relative);
                if ((File.Exists(file) ? await HashAsync(file, token) : "") != expected)
                {
                    throw new StudioXException("AG32_LOGIC_CHANGED", "构建期间输入已变化：" + relative);
                }
            }
            if (!await InputsCurrentAsync(root, hashes, settings, token) ||
                (await catalog.ResolveAsync(logicTools.ToolsetId, logicTools.ToolsetVersion, logicTools.CompilerId, token)).Fingerprint != native.Fingerprint ||
                (await catalog.ResolveAsync(mapping.ToolsetId, mapping.ToolsetVersion, mapping.CompilerId, token)).Fingerprint != tools.Fingerprint)
            {
                throw new StudioXException("AG32_LOGIC_CHANGED", "构建期间源码集合或工具发生变化，请重新编译。");
            }
            var artifacts = new Dictionary<string, string>();
            foreach (var name in new[] { "pins.bin", "pins.v", "pins.hx", "pins.vex", "pins.vqm", "pins_routed.v", "studiox-clocks.sdc", "studiox-gpio.asf", "fmax.rpt" }.Concat(Ag32NativeTiming.ReportFiles))
            {
                var file = Path.Combine(run, name);
                artifacts[Path.GetRelativePath(root, file).Replace('\\', '/')] = await HashAsync(file, token);
            }
            var imageRelative = Path.GetRelativePath(root, image).Replace('\\', '/');
            var receipt = new Ag32NativeBuildReceipt(1, settings, hashes, artifacts, tools.Fingerprint, native.Fingerprint,
                imageRelative, HdlSchematicInputs.Digest(hashes, settings.Inputs));
            await JsonStore.WriteAsync(PathBoundary.Resolve(root, Ag32NativeBuildReceipt.RelativePath), receipt, token);
            log.AppendLine($"自定义逻辑构建成功：{new FileInfo(image).Length:N0} 字节。时序诊断见 {run}");
            await File.WriteAllTextAsync(logPath, log.ToString(), token);
            return new(true, log.ToString(), artifacts.Keys.Select(file => PathBoundary.Resolve(root, file)).ToArray(), logPath, 0);
        }
        catch (Exception error)
        {
            if (!prepared)
            {
                throw;
            }
            Invalidate(root);
            if (error is StudioXException { Code: "AG32_LOGIC_TIMING" })
            {
                File.Delete(Path.Combine(run, "pins.bin"));
            }
            log.AppendLine(error.ToString());
            await File.WriteAllTextAsync(logPath, log.ToString(), CancellationToken.None);
            if (error is OperationCanceledException)
            {
                throw;
            }
            return new(false, log.ToString(), [], logPath, 1);
        }
        finally
        {
            try
            {
                if (privateRuntime is not null)
                {
                    licensing.RemovePrivateRuntime(privateRuntime);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        async Task RunAsync(string executable, string[] arguments, string phase, Dictionary<string, string> environment)
        {
            progress?.Report(phase + "…");
            var request = new ProcessRequest(executable, arguments, run, TimeSpan.FromMinutes(10), environment,
                RemoveEnvironment: ToolsetEnvironment.AmbientVariables.Concat(["ALTA_HOME", "YOSYS_DATDIR", "YOSYS_ABC_EXECUTABLE"]).ToArray(), Output: output);
            await RecordAsync(phase, await new ProcessRunner().RunAsync(request with
            {
                WriteDirectories = privateRuntime is null ? [run] : [run, privateRuntime]
            }, token));
        }

        async Task RecordAsync(string phase, ProcessResult result)
        {
            log.AppendLine("[" + phase + "]");
            log.AppendLine(result.StandardOutput).AppendLine(result.StandardError).AppendLine($"exit={result.ExitCode}; timeout={result.TimedOut}");
            await File.WriteAllTextAsync(logPath, log.ToString(), token);
            if (!result.Success)
            {
                throw new StudioXException("AG32_LOGIC_TOOL", phase + "失败。原始日志：" + logPath);
            }
        }
    }
}
