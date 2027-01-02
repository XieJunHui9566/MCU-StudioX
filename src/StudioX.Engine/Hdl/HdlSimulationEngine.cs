namespace StudioX.Engine.Hdl;

using System.Globalization;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>用内置 Icarus 执行有时间上限的 RTL testbench，输出独立 VCD 与完整诊断。</summary>
public sealed class HdlSimulationEngine(ToolsetCatalog catalog)
{
    public async Task CreateTestbenchAsync(string root, string relative, string top, CancellationToken token = default)
    {
        await HdlSchematicInputs.RequireProjectAsync(root, token);
        if (!Regex.IsMatch(top, @"\A[A-Za-z_][A-Za-z0-9_$]*\z") || Path.GetExtension(relative) is not (".v" or ".sv"))
        {
            throw new StudioXException("HDL_SIM_BENCH", "请填写合法 testbench 顶层模块及 .v/.sv 工程相对路径。");
        }
        var path = PathBoundary.Resolve(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 新工程带空白 testbench。对文件独占检查后再写入，保护已有测试。
        await using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (stream.Length != 0)

        {
            throw new StudioXException("HDL_SIM_BENCH_EXISTS", "testbench 已有内容。请选择其他文件名或直接编辑当前文件。");
        }
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(($"`timescale 1ns/1ps\nmodule {top};\n" +
            "  // 在此声明激励信号，实例化待测模块，并连接端口。\n" +
            "  // 使用 # 延迟驱动时钟、复位与数据，用 $fatal 检查实际输出。\n" +
            "  // StudioX 自动生成 VCD；完成所有断言后调用 $finish。\n" +
            "  initial begin\n    #1;\n    $fatal(1, \"TODO: connect DUT and add assertions\");\n  end\nendmodule\n").AsMemory(), token);
    }

    public async Task<bool> IsCurrentAsync(HdlSimulationResult result, CancellationToken token = default)
    {
        var hashes = result.Inputs.Where(pair => pair.Key != HdlSimulationSettings.RelativePath).ToDictionary();
        var settingsPath = PathBoundary.Resolve(result.ProjectDirectory, HdlSimulationSettings.RelativePath);
        return await HdlSchematicInputs.IsCurrentAsync(result.ProjectDirectory, hashes, result.Settings.Inputs, token) &&
            (File.Exists(settingsPath) ? await Ag32NativeBuildService.HashAsync(settingsPath, token) : "") == result.Inputs[HdlSimulationSettings.RelativePath];
    }
    public async Task<HdlSimulationSettings> ReadSettingsAsync(string root, CancellationToken token = default)
    {
        await HdlSchematicInputs.RequireProjectAsync(root, token);
        var path = PathBoundary.Resolve(root, HdlSimulationSettings.RelativePath);
        if (File.Exists(path))
        {
            return await JsonStore.ReadAsync<HdlSimulationSettings>(path, token);
        }
        var logic = await new Ag32NativeBuildService(catalog).ReadSettingsAsync(root, token);
        return new(1, logic.Sources, logic.IncludeDirectories, logic.Defines, HdlSimulationSettings.DefaultTestbenchFile, HdlSimulationSettings.DefaultTestbenchTop);
    }

    public async Task SaveSettingsAsync(string root, HdlSimulationSettings settings, CancellationToken token = default)
    {
        await HdlSchematicInputs.RequireProjectAsync(root, token);
        Validate(root, settings);
        await JsonStore.WriteAsync(PathBoundary.Resolve(root, HdlSimulationSettings.RelativePath), settings, token);
    }

    public static void Validate(string root, HdlSimulationSettings settings)
    {
        if (settings.FormatVersion != 1 || settings.Sources is null || settings.IncludeDirectories is null || settings.Defines is null ||
            string.IsNullOrWhiteSpace(settings.TestbenchFile) || string.IsNullOrWhiteSpace(settings.TestbenchTop) ||
            settings.DurationNanoseconds is < 1 or > HdlSimulationSettings.MaximumDurationNanoseconds ||
            settings.TimeoutSeconds is < 1 or > HdlSimulationSettings.MaximumTimeoutSeconds)
        {
            throw new StudioXException("HDL_SIM_SETTINGS", "请指定 testbench 顶层、1 ns 至 1 小时的仿真时长上限和 1 至 3600 秒的运行超时。");
        }
        if (settings.CaptureStartNanoseconds < 0 || settings.CaptureStartNanoseconds >= settings.DurationNanoseconds)

        {
            throw new StudioXException("HDL_SIM_SETTINGS", "开始记录时间必须非负且早于仿真时长上限。");
        }
        if (settings.WaveformSignals?.Any(signal => !HdlSimulationSignals.IsRelativeName(signal)) == true)
        {
            throw new StudioXException("HDL_SIM_SETTINGS", "记录信号必须使用相对 testbench 顶层的 Verilog 名称，每行一个，例如 led 或 dut.counter。");
        }
        HdlSchematicInputs.Validate(root, settings.Inputs);
    }

    public Task<string[]> ListWaveformSignalsAsync(string projectDirectory, HdlSimulationSettings settings,
        IReadOnlyDictionary<string, string>? drafts = null, CancellationToken token = default) => Task.Run(async () =>
    {
        var root = Path.GetFullPath(projectDirectory);
        await HdlSchematicInputs.RequireProjectAsync(root, token);
        settings = settings with
        {
            WaveformSignals = null
        };
        Validate(root, settings);
        var tools = await catalog.ResolveAsync("hdl.iverilog", "14.0.0", "iverilog", token);
        using var workspace = new ToolWorkspace();
        var run = workspace.TemporaryDirectory;
        try
        {
            await HdlSchematicInputs.SnapshotAsync(root, Path.Combine(run, "source"), settings.Inputs, token, drafts);
            using var session = new IcarusSession(tools, run);
            var arguments = await CaptureArgumentsAsync(settings, session.Library, run, token);
            await ExecuteAsync(session, tools, "iverilog", arguments, run, settings.TimeoutSeconds, "读取 testbench 信号", token);
            return HdlSimulationSignals.Read(Path.Combine(run, "simulation.vvp"), settings.TestbenchTop, token);
        }
        finally
        {
            Directory.Delete(run, recursive: true);
        }
    }, token);

    public Task<HdlSimulationResult> RunAsync(string projectDirectory, HdlSimulationSettings settings, CancellationToken token = default,
        IProgress<string>? progress = null, IProgress<string>? output = null) =>
        Task.Run(() => RunCoreAsync(Path.GetFullPath(projectDirectory), settings, token, progress, output), token);

    private async Task<HdlSimulationResult> RunCoreAsync(string root, HdlSimulationSettings settings, CancellationToken token,
        IProgress<string>? progress, IProgress<string>? output)
    {
        await HdlSchematicInputs.RequireProjectAsync(root, token);
        Validate(root, settings);
        progress?.Report("校验 RTL 仿真工具…");
        var tools = await catalog.ResolveAsync("hdl.iverilog", "14.0.0", "iverilog", token, progress: progress);
        var run = HdlSchematicInputs.CreateRunDirectory(root, "hdl-simulation");
        var source = Path.Combine(run, "source");
        Directory.CreateDirectory(source);
        var hashes = await HdlSchematicInputs.SnapshotAsync(root, source, settings.Inputs, token);
        var settingsPath = PathBoundary.Resolve(root, HdlSimulationSettings.RelativePath);
        hashes[HdlSimulationSettings.RelativePath] = File.Exists(settingsPath) ? await Ag32NativeBuildService.HashAsync(settingsPath, token) : "";
        var logPath = Path.Combine(run, "simulation.log");
        using (var session = new IcarusSession(tools, run))
        {
            var arguments = await CaptureArgumentsAsync(settings, session.Library, run, token);
            await ExecuteAsync(session, tools, "iverilog", arguments, run, settings.TimeoutSeconds, "编译 testbench", token,
                logPath, progress, output, settings.TestbenchTop);
            await ExecuteAsync(session, tools, "vvp", ["-n", "-M", session.Library, "simulation.vvp"], run, settings.TimeoutSeconds,
                "RTL 事件仿真", token, logPath, progress, output);
        }
        var vcd = Path.Combine(run, "wave.vcd");
        if (settings.CaptureStartNanoseconds > 0 && (!File.Exists(vcd) || new FileInfo(vcd).Length == 0))

        {
            throw new StudioXException("HDL_SIM_CAPTURE_START", $"未在 {settings.CaptureStartNanoseconds} ns 开始记录。请检查 testbench 是否提前结束，或调早开始记录时间。日志：" + logPath);
        }
        if (!File.Exists(vcd))
        {
            throw new StudioXException("HDL_SIM_WAVE", "testbench 未产生预期 VCD；请勿覆盖自动记录器的 $dumpfile。日志：" + logPath);
        }
        // $display 可能产生数百万行输出。完整日志在磁盘保留，界面只收集有界的诊断摘要。
        var reachedTimeLimit = false;
        var warnings = new List<string>();
        HdlSimulationStop? stop = null;
        var continuation = false;
        var omitted = false;
        await foreach (var line in File.ReadLinesAsync(logPath, token))
        {
            if (line.Contains("Dump file limit", StringComparison.OrdinalIgnoreCase))

            {
                throw VcdReader.WaveLimit($"波形超过 {VcdReader.MaximumMiB} MiB，原始日志位于 {logPath}");
            }
            if (line == "STUDIOX_SIMULATION_TIME_LIMIT")
            {
                reachedTimeLimit = true;
            }
            if (line.StartsWith("source", StringComparison.Ordinal) && line.Contains(" called at ", StringComparison.Ordinal))

            {
                stop = FindStopLocation(line, hashes) ?? stop;
            }
            if (continuation && line.Length > 0 && char.IsWhiteSpace(line[0]))
            {
                if (warnings[^1].Length + line.Length < 4096)
                {
                    warnings[^1] += "\n" + line;
                }
                else
                {
                    omitted = true;
                }
                continue;
            }
            continuation = false;
            if (!line.Contains("warning", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (warnings.Count == 256)
            {
                omitted = true;
                continue;
            }
            if (line.Length > 4096)
            {
                omitted = true;
            }
            warnings.Add(line.Length > 4096 ? line[..4096] : line);
            continuation = true;
        }
        if (omitted)
        {
            warnings.Add("警告摘要已省略部分内容，完整诊断见 " + logPath);
        }
        if (reachedTimeLimit)
        {
            warnings.Add("已达到仿真时间上限；这不代表 testbench 中的全部断言已执行。");
        }
        progress?.Report("读取 VCD 波形…");
        var waveform = VcdReader.Read(vcd, token);
        var current = hashes.Where(pair => pair.Key != HdlSimulationSettings.RelativePath).ToDictionary();
        if (!await HdlSchematicInputs.IsCurrentAsync(root, current, settings.Inputs, token) ||
            (File.Exists(settingsPath) ? await Ag32NativeBuildService.HashAsync(settingsPath, token) : "") != hashes[HdlSimulationSettings.RelativePath])

        {
            throw new StudioXException("HDL_SIM_CHANGED", "仿真期间源码或设置发生变化，结果只保留为历史记录：" + run);
        }
        var report = new HdlSimulationResult(root, settings, waveform, vcd, logPath, hashes, tools.Fingerprint, warnings.ToArray())
        {
            ReachedTimeLimit = reachedTimeLimit,
            StopLocation = reachedTimeLimit ? null : stop
        };
        // VCD 是事件的唯一持久副本，索引只存摘要，避免端口别名让 JSON 成倍膨胀。
        await JsonStore.WriteAsync(Path.Combine(run, "result.json"), new
        {
            report.ProjectDirectory,
            report.Settings,
            report.VcdPath,
            report.LogPath,
            report.Inputs,
            report.ToolFingerprint,
            report.Warnings,
            report.ReachedTimeLimit,
            report.StopLocation,
            report.Waveform.NanosecondsPerTick,
            report.Waveform.EndTick,
            signals = report.Waveform.Signals.Select(signal => new { signal.Name, signal.Width, changes = signal.Changes.Length })
        }, token);
        return report;
    }

    private static HdlSimulationStop? FindStopLocation(string text, Dictionary<string, string> inputs)
    {
        // 只导航到本次快照中的工程文件。$finish(0) 等情形可能没有源码位置。
        var match = Regex.Match(text, @"^source[/\\](?<file>.+):(?<line>[0-9]+): (?<task>\$(?:stop|finish)) called at ");
        if (!match.Success)
        {
            return null;
        }
        var file = match.Groups["file"].Value.Replace('\\', '/');
        var source = inputs.Keys.FirstOrDefault(path => path.Replace('\\', '/').Equals(file, StringComparison.OrdinalIgnoreCase));
        if (source is not null && int.TryParse(match.Groups["line"].Value, out var number) && number > 0)

        {
            return new(match.Groups["task"].Value, source, number);
        }
        return null;
    }

    private static async Task<List<string>> CaptureArgumentsAsync(HdlSimulationSettings settings, string library, string run, CancellationToken token)
    {
        var recorded = settings.WaveformSignals is { Length: > 0 } signals
            ? string.Join(", ", signals.Distinct(StringComparer.Ordinal).Select(signal => $"{settings.TestbenchTop}.{signal}"))
            : settings.TestbenchTop;
        // 延迟的是记录器，testbench 从零运行，超时时刻和 VCD tick 都是绝对时间。
        var start = settings.CaptureStartNanoseconds == 0 ? "" :
            "#(64'd" + settings.CaptureStartNanoseconds.ToString(CultureInfo.InvariantCulture) + ");\n";
        var capture = "`timescale 1ns/1ps\nmodule studiox_capture;\ninitial begin\n" + start +
            "$dumpfile(\"wave.vcd\");\n$dumpvars(0, " + recorded + ");\n$dumplimit(" + VcdReader.MaximumBytes +
            ");\nend\ninitial begin\n#(64'd" + settings.DurationNanoseconds.ToString(CultureInfo.InvariantCulture) +
            ");\n$display(\"\\nSTUDIOX_SIMULATION_TIME_LIMIT\");\n$finish;\nend\nendmodule\n";
        await File.WriteAllTextAsync(Path.Combine(run, "capture.v"), capture, token);
        var arguments = new List<string> { "-B", library, "-g2012", "-gspecify", "-Wall", "-s", settings.TestbenchTop,
            "-s", "studiox_capture", "-o", "simulation.vvp" };
        foreach (var directory in settings.IncludeDirectories)
        {
            arguments.AddRange(["-I", directory == "." ? "source" : "source/" + directory]);
        }
        foreach (var define in settings.Defines)
        {
            arguments.AddRange(["-D", define]);
        }
        arguments.AddRange(settings.Inputs.Sources.Select(file => "source/" + file));
        arguments.Add("capture.v");
        return arguments;
    }

    private static async Task ExecuteAsync(IcarusSession session, ResolvedToolset tools, string executable, IReadOnlyList<string> args,
        string run, int timeout, string phase, CancellationToken token, string? logPath = null,
        IProgress<string>? progress = null, IProgress<string>? output = null, string? captureTop = null)
    {
        progress?.Report(phase);
        using var writer = logPath is null ? null : new StreamWriter(logPath, true);
        writer?.WriteLine("[" + phase + "]");
        var result = await session.RunAsync(executable, new(tools.Tool(executable), args, run, TimeSpan.FromSeconds(timeout),
            ToolsetEnvironment.Create(tools), RemoveEnvironment: ["IVERILOG_ICONFIG", "IVERILOG_VPI_MODULE_PATH", "VVP_DUMPER"],
            Output: writer is null ? output : new LogProgress(writer, output), StreamCompleteOutput: true)
        {
            WriteDirectories = [run]
        },
            executable == "iverilog" ? "simulation.vvp" : "wave.vcd", token);
        writer?.WriteLine($"exit={result.ExitCode}; timeout={result.TimedOut}");
        if (result.Success)
        {
            return;
        }

        var diagnostics = result.StandardError + "\n" + result.StandardOutput;
        var log = logPath is null ? "" : "\n原始日志：" + logPath;
        if (result.TimedOut)

        {
            throw new StudioXException("HDL_SIM_TIMEOUT", $"{phase}已超过 {timeout} 秒实际运行时间。请检查零延迟循环，或调大「运行超时」后重试。" + log + "\n" + diagnostics);
        }
        if (captureTop is not null)
        {
            var missing = HdlSimulationSignals.Missing(diagnostics, captureTop);
            if (missing.Length != 0)
            {
                var names = string.Join("、", missing.Select(name => $"「{name}」"));
                throw new StudioXException("HDL_SIM_SIGNAL", $"testbench 中找不到记录信号 {names}。请用「选择信号」重新选择。" + log);
            }
        }
        throw new StudioXException("HDL_SIM_FAILED", phase + $"失败（退出码 {result.ExitCode}，超时 {result.TimedOut}）。" + log + "\n" + diagnostics);
    }

    private sealed class LogProgress(StreamWriter writer, IProgress<string>? output) : IProgress<string>
    {
        public void Report(string value)
        {
            lock (writer)
            {
                writer.Write(value);
            }
            output?.Report(value);
        }
    }
}
