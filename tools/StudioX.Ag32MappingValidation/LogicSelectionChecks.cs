using StudioX.Engine.Hdl;
using StudioX.Foundation;

internal static class LogicSelectionChecks
{
    private enum Scenario
    {
        Improved, SameMargin, WorseSetup, WorseMargin, NegativeHold, NewUncovered, MissingClock,
        ChangedSdc, MissingImage, MissingReport, ToolFailure, Cancelled
    }

    private const string Sdc = "create_clock -period 5.000 [get_ports clk]\n";
    private static readonly string[] LayoutFiles = [.. Ag32NativeTiming.ReportFiles,
        "route.tcl", "fmax.rpt", "pins_routed.v", "alta_db/test", "pins.vqm", "pins.bin", "map.tcl", "mapper.log"];
    private static readonly string[] Maps = ["Logic.v", "Selector.v"];

    internal static async Task RunAsync()
    {
        foreach (var scenario in Enum.GetValues<Scenario>())
        {
            await CheckAsync(scenario);
        }
        await CheckSuccessiveImprovementsAsync();
        Console.WriteLine("PASS AG32 logic candidate timing, path coverage, rollback and bitstream ownership");
    }

    private static async Task CheckSuccessiveImprovementsAsync()
    {
        using var work = new ToolWorkspace();
        var run = work.DirectoryPath;
        var best = await WriteLayoutAsync(run, "original", null);
        foreach (var (owner, scenario) in new[] { ("first", Scenario.SameMargin), ("second", Scenario.Improved),
            ("third", Scenario.WorseMargin) })

        {
            best = await Ag32RouteSelection.TryImproveAsync(run, best, () => WriteLayoutAsync(run, owner, scenario),
                            _ =>
                            {
                            }, default);
        }
        // 第三次尝试失败后必须恢复第二次的完整结果，同时保留最初用于核对约束的报告。
        if (best.Setup != 0.8m || best.Margin != 0.6m ||
            Directory.GetFiles(run, "pins.bin", SearchOption.AllDirectories).Length != 1 ||
            LayoutFiles.Any(file => File.ReadLines(Path.Combine(run, file)).First() != "second") ||
            File.ReadLines(Path.Combine(run, "original-route", "supra.log")).First() != "original")

        {
            throw new InvalidDataException("Consecutive timing improvements mixed up the selected layout.");
        }
    }

    private static async Task CheckAsync(Scenario scenario)
    {
        using var work = new ToolWorkspace();
        using var cancellation = new CancellationTokenSource();
        var run = work.DirectoryPath;
        string PathOf(string file) => Path.Combine(run, file);
        var original = await WriteLayoutAsync(run, "original", null);
        Ag32NativeTiming? candidate = null;
        var calls = 0;
        async Task<Ag32NativeTiming> Attempt()
        {
            if (++calls != 1 || File.Exists(PathOf("pins.bin")) || Directory.Exists(PathOf("alta_db")))

            {
                throw new InvalidDataException($"Stale layout or repeated attempt in {scenario}.");
            }
            foreach (var map in Maps)
            {
                File.WriteAllText(PathOf(map), "candidate");
            }
            if (scenario == Scenario.ToolFailure)
            {
                // 工具中断时，尚未写全的候选文件也不能和原始布局混用。
                File.WriteAllText(PathOf("mapper.log"), "candidate");
                throw new StudioXException("AG32_LOGIC_TOOL", "Simulated mapping failure.");
            }
            candidate = await WriteLayoutAsync(run, "candidate", scenario);
            if (scenario == Scenario.MissingImage)
            {
                File.Delete(PathOf("pins.bin"));
            }
            if (scenario == Scenario.MissingReport)
            {
                File.Delete(PathOf("hold.rpt"));
            }
            if (scenario == Scenario.Cancelled)
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }
            return candidate;
        }

        var accepted = scenario is Scenario.Improved or Scenario.SameMargin;
        try
        {
            var chosen = await Ag32RouteSelection.TryImproveAsync(run, original, Attempt, _ =>
            {
            }, cancellation.Token);
            if (scenario == Scenario.Cancelled || chosen != (accepted ? candidate : original))

            {
                throw new InvalidDataException($"Incorrect timing selection or lost cancellation in {scenario}.");
            }
        }
        catch (OperationCanceledException) when (scenario == Scenario.Cancelled && cancellation.IsCancellationRequested)
        {
        }

        var owner = accepted ? "candidate" : "original";
        if (calls != 1 || File.ReadAllText(PathOf("studiox-clocks.sdc")) != Sdc ||
            Directory.GetFiles(run, "pins.bin", SearchOption.AllDirectories).Length != 1 ||
            LayoutFiles.Any(file => File.ReadLines(PathOf(file)).First() != owner) ||
            Maps.Any(file => accepted ? File.ReadAllText(PathOf(file)) != owner : File.Exists(PathOf(file))))

        {
            throw new InvalidDataException($"Mismatched AG32 layout artifacts in {scenario}.");
        }
    }

    private static async Task<Ag32NativeTiming> WriteLayoutAsync(string run, string owner, Scenario? scenario)
    {
        // 原布局受保持余量限制，分别验证改善建立但损失最小余量、改善最小余量但损失建立的情形。
        var (setup, hold) = scenario switch
        {
            null => ("0.450", "0.250"),
            Scenario.SameMargin => ("0.800", "0.250"),
            Scenario.WorseSetup => ("0.400", "0.500"),
            Scenario.WorseMargin => ("0.800", "0.200"),
            Scenario.NegativeHold => ("0.800", "-0.100"),
            _ => ("0.800", "0.600")
        };
        Directory.CreateDirectory(Path.Combine(run, "alta_db"));
        void Write(string file, string body) => File.WriteAllText(Path.Combine(run, file), owner + "\n" + body);
        foreach (var file in LayoutFiles)
        {
            Write(file, "");
        }
        File.WriteAllText(Path.Combine(run, "studiox-clocks.sdc"), scenario == Scenario.ChangedSdc ? Sdc.Replace("5.000", "6.000") : Sdc);
        // 覆盖率相同，只有端点变化。保留同一组时钟，只移除一条跨域保持路径。
        var endpoint = scenario == Scenario.NewUncovered ? "in => reg" : "reg => out";
        var coverage = $"Coverage report\nUser constraints covered 2 connections out of 3 total,\nUncovered connection: {endpoint}\n";
        Write("coverage.rpt", coverage);
        Write("setup.rpt", $"Worst {setup}, Best 2.000\n" + coverage);
        Write("hold.rpt", $"Worst {hold}, Best 2.000\n" + coverage);
        var log = $"""
            *** Post Routing Timing Report ***
            Fmax report
              User constraint: 200.000MHz, Fmax: 220.000MHz, Clock: clk
              User constraint: 8.000MHz, Fmax: 220.000MHz, Clock: ref
            Clock transfer report:
              Worst setup: {setup}, with clock clk
              Worst hold: {hold}, with clock clk
              Worst setup: 1.000, from clock clk to ref
            """ + "\n";
        if (scenario != Scenario.MissingClock)
        {
            log += "  Worst hold: 1.000, from clock clk to ref\n";
        }
        log += coverage;
        Write("supra.log", log);
        return await Ag32NativeTiming.ReadAsync(run, log, true, default);
    }
}
