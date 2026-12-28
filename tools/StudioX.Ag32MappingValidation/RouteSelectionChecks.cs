using StudioX.Engine.Hdl;
using StudioX.Foundation;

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
        Console.WriteLine("PASS bounded route selection, coverage and matching bitstream");
    }

    private static Task CheckAsync(int expected, params Ag32NativeTiming[] results) =>
        CheckAttemptsAsync(expected, false, results);

    private static async Task CheckAttemptsAsync(int expected, bool compareAll, Ag32NativeTiming[] results)
    {
        using var work = new ToolWorkspace();
        var run = work.DirectoryPath;
        var calls = 0;
        string[] reports = [.. Ag32NativeTiming.ReportFiles, "route.tcl", "fmax.rpt", "pins_routed.v", "alta_db/test"];
        int[] seeds = [666, 888, 321];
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
        var chosen = await Ag32RouteSelection.RunAsync(run, true, true, Route, _ =>
        {
        }, default, compareAll);
        if (calls != results.Length || chosen != results[expected] ||
            reports.Append("pins.bin").Any(file => File.ReadAllText(Path.Combine(run, file)) != expected.ToString()) ||
            Directory.GetFiles(run, "pins.bin", SearchOption.AllDirectories).Length != 1)

        {
            throw new InvalidDataException("Route, reports and bitstream are inconsistent.");
        }
    }
}
