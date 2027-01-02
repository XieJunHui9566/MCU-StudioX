using StudioX.Engine.Hdl;
using StudioX.Foundation;
using static StudioX.Engine.Hdl.Ag32TimingOptimization;

internal static class RouteSelectionChecks
{
    internal static async Task RunAsync()
    {
        static Ag32NativeTiming Result(decimal setup, decimal hold = 0.6m) =>
            new(setup, hold, 2, 2, "", []);

        var partial = Result(0.9m) with
        {
            Covered = 1,
            Uncovered = ["a => b"]
        };
        foreach (var constrained in new[] { false, true })

        {
            if (Ag32RouteSelection.ShouldOptimize(Result(0.01m), constrained, Fast) ||
                            !Ag32RouteSelection.ShouldOptimize(Result(-0.01m), constrained, Fast) ||
                            !Ag32RouteSelection.ShouldOptimize(Result(0.01m), constrained, Balanced) ||
                            Ag32RouteSelection.ShouldOptimize(Result(1), constrained, Balanced) ||
                            !Ag32RouteSelection.ShouldOptimize(Result(1), constrained, HighPerformance) ||
                            Ag32RouteSelection.ShouldOptimize(Result(1) with
                            {
                                Hold = null
                            }, constrained, HighPerformance))

            {
                throw new InvalidDataException("Unexpected timing optimization policy.");
            }
        }
        await CheckAttemptsAsync(0, false, [Result(0.01m)], mode: Fast);
        await CheckAttemptsAsync(1, false, [Result(-0.1m), Result(0.01m)], Result(-0.2m), Fast);
        await CheckAttemptsAsync(3, false, [Result(0.9m), Result(1), Result(0.4m), Result(1.2m), Result(0.5m)],
            Result(0.2m), HighPerformance);
        await CheckAttemptsAsync(4, false, [Result(1), Result(0.9m), Result(0.8m), Result(1.1m), Result(1.2m)],
            Result(0.2m), HighPerformance, reuse: true);
        await CheckAsync(0, Result(0.4m));
        await CheckAsync(0, Result(0.3m), Result(0.8m, 0.1m));
        await CheckAsync(0, Result(0.1m), partial);
        await CheckAsync(1, Result(-0.1m), Result(0.3m));
        await CheckAsync(1, Result(0.1m), Result(0.2m), Result(-0.1m));
        await CheckAsync(2, Result(-0.2m), Result(-0.1m), Result(0.08m));
        await CheckAsync(2, Result(0.1m), Result(0.15m), Result(0.25m));
        await CheckAttemptsAsync(0, true, [Result(0.5m), Result(-0.1m), Result(0.4m)]);
        await CheckAttemptsAsync(2, true, [Result(-0.1m), Result(-0.2m), Result(0.4m)]);
        await CheckAsync(0, partial);
        var original = partial with
        {
            Setup = -1.2m
        };
        await CheckAttemptsAsync(0, false, [partial], original);
        await CheckAttemptsAsync(1, false, [Result(0.65m), Result(0.82m), Result(0.75m)], original);
        await CheckAttemptsAsync(0, false, [Result(0.72m), Result(0.97m, 0.03m), Result(-0.02m)], original);
        await CheckAttemptsAsync(1, false, [original, partial with { Setup = 0.03m }, original], original);
        try
        {
            await CheckAttemptsAsync(0, false, [partial with { Uncovered = ["new => path"] }], original);
            throw new InvalidDataException("A new uncovered path was accepted.");
        }
        catch (StudioXException ex) when (ex.Code == "AG32_LOGIC_TIMING")
        {
        }
        foreach (var rejected in new[] { partial, Result(-0.1m), Result(0.2m, -0.1m), Result(1) with { Hold = null } })
        {
            try
            {
                rejected.RequirePassing("test", true);
                throw new InvalidDataException("An incomplete or failing IP timing report passed.");
            }
            catch (StudioXException ex) when (ex.Code == "AG32_LOGIC_TIMING")
            {
            }
        }
        await CheckClockPathsAsync();
        Console.WriteLine("PASS bounded route selection, clock paths, coverage and matching bitstream");
    }

    private static async Task CheckClockPathsAsync()
    {
        using var work = new ToolWorkspace();
        var run = work.DirectoryPath;
        const string coverage = "Coverage report\n  User constraints covered 2 connections out of 2 total, coverage: 100%\n";
        await File.WriteAllTextAsync(Path.Combine(run, "coverage.rpt"), coverage);
        foreach (var file in new[] { "setup.rpt", "hold.rpt" })

        {
            await File.WriteAllTextAsync(Path.Combine(run, file), "Worst 0.615, Best 3.553\n" + coverage);
        }
        const string report = """
            *** Post Routing Timing Report ***
            Fmax report
              User constraint: 8.000MHz, Fmax: 203.335MHz, Clock: PIN_HSE
              User constraint: 200.000MHz, Fmax: 203.335MHz, Clock: pll_inst|clkout0
            Clock transfer report:
              Worst setup: 120.082, with clock PIN_HSE
              Worst setup:   0.082, with clock pll_inst|clkout0
              Worst setup:   0.123, from clock pll_inst|clkout0 to PIN_HSE
              Worst  hold:   0.615, with clock PIN_HSE
              Worst  hold:   0.615, with clock pll_inst|clkout0
              Worst  hold:   0.498, from clock pll_inst|clkout0 to PIN_HSE
            Coverage report
            """;
        Task<Ag32NativeTiming> Read(string text) => Ag32NativeTiming.ReadAsync(run, text, true, default);
        var baseline = await Read(report);
        (await Read(report.Replace("200.000MHz", "200MHz").Replace("203.335MHz", "220MHz")
            .Replace("0.082,", "0.450,"))).RequireSameClockPaths(baseline);
        foreach (var changed in new[]
        {
            string.Join("\n", report.Split('\n').Where(line => !line.Contains("pll_inst|clkout0"))),
            report.Replace("200.000MHz", "160.000MHz"),
            report.Replace("pll_inst|clkout0", "pll_inst|clkout3"),
            report.Replace("Worst setup:   0.082, with clock pll_inst|clkout0", ""),
            report.Replace("Worst  hold:   0.615, with clock pll_inst|clkout0", ""),
            report.Replace("from clock pll_inst|clkout0 to PIN_HSE", "from clock PIN_HSE to pll_inst|clkout0"),
            report.Replace("Worst  hold:   0.498, from clock pll_inst|clkout0 to PIN_HSE", "")
        })
        {
            // 旧轮次的完整报告不能替代当前轮次缺少的路径。
            var candidate = await Read(report + "\n" + changed);
            try
            {
                candidate.RequireSameClockPaths(baseline);
                throw new InvalidDataException("Missing clock path or changed clock target was accepted.\n" + changed);
            }
            catch (StudioXException ex) when (ex.Code == "AG32_LOGIC_TIMING")
            {
            }
        }
    }

    private static Task CheckAsync(int expected, params Ag32NativeTiming[] results) =>
        CheckAttemptsAsync(expected, false, results);

    private static async Task CheckAttemptsAsync(int expected, bool compareAll, Ag32NativeTiming[] results,
        Ag32NativeTiming? baseline = null, Ag32TimingOptimization mode = Balanced, bool reuse = false)
    {
        using var work = new ToolWorkspace();
        var run = work.DirectoryPath;
        var calls = 0;
        string[] reports = [.. Ag32NativeTiming.ReportFiles, "route.tcl", "fmax.rpt", "pins_routed.v", "alta_db/test"];
        int[] seeds = baseline is null ? [666, 888, 321] : reuse ? [3, 42, 137, 17, 97] : [321, 888, 3, 42, 137];
        Task<Ag32NativeTiming> Route(int? seed)
        {
            if (calls >= seeds.Length || seed != seeds[calls])

            {
                throw new InvalidDataException("The router retried or skipped a seed.");
            }
            if (File.Exists(Path.Combine(run, "pins.bin")) || Directory.Exists(Path.Combine(run, "alta_db")))

            {
                throw new InvalidDataException("The previous route leaked into the next attempt.");
            }
            Directory.CreateDirectory(Path.Combine(run, "alta_db"));
            foreach (var file in reports.Append("pins.bin"))

            {
                File.WriteAllText(Path.Combine(run, file), calls.ToString());
            }
            return Task.FromResult(results[calls++]);
        }
        var chosen = await Ag32RouteSelection.RunAsync(run, baseline is null, true, Route, _ =>
        {
        }, default,
            compareAll, baseline, reuse, mode);
        if (calls != results.Length || chosen != results[expected] ||
            reports.Append("pins.bin").Any(file => File.ReadAllText(Path.Combine(run, file)) != expected.ToString()) ||
            Directory.GetFiles(run, "pins.bin", SearchOption.AllDirectories).Length != 1)

        {
            throw new InvalidDataException("Route, reports and bitstream are inconsistent.");
        }
    }
}
