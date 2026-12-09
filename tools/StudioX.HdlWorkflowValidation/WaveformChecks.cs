using StudioX.Engine;
using StudioX.Engine.Hdl;

internal static class WaveformChecks
{
    internal static async Task RunAsync(string repository, string output, string original)
    {
        var root = Path.Combine(output, "waveform-fixture");
        Directory.CreateDirectory(Path.Combine(root, ".studiox"));
        File.Copy(Path.Combine(original, ".studiox/project.json"), Path.Combine(root, ".studiox/project.json"), true);
        var engine = new HdlSimulationEngine(new ToolsetCatalog(Path.Combine(repository, "artifacts/tool-runtime/toolsets")));
        var config = new HdlSimulationSettings(1, [], [], [], "bench.v", "bench", 3_600_000_000_000, 30);
        await File.WriteAllTextAsync(Path.Combine(root, "bench.v"), """
            `timescale 1ns/1ps
            module bench;
              reg [0:3] ascending;
              wire [7:4] descending = ascending;
              initial begin
                ascending = 4'b0000;
                #20 ascending = 4'b0001;
                #30 ascending = 4'bx1z1;
                #50 ascending = 4'bzx00;
                #60_000_000_000 ascending = 4'b0000;
                #1_000_000;
                $stop;
              end
            endmodule
            """);
        var stopped = await engine.RunAsync(root, config);
        Check(stopped.Waveform.EndTick * stopped.Waveform.NanosecondsPerTick == 60_001_000_100m &&
            !stopped.ReachedTimeLimit && stopped.StopLocation is { Task: "$stop", File: "bench.v", Line: 12 },
            "超过旧 10 秒上限后仍可定位 testbench 的结束语句，尾部静止区间和 ps 精度保留");
        var atLimit = await engine.RunAsync(root, config with
        {
            DurationNanoseconds = 30_000_000_000
        });
        Check(atLimit.ReachedTimeLimit && atLimit.StopLocation is null &&
            atLimit.Waveform.EndTick * atLimit.Waveform.NanosecondsPerTick == 30_000_000_000m &&
            atLimit.Warnings.Any(warning => warning.Contains("时间上限")), "IDE 在 30 秒时结束仿真并显示上限提示");
        var ascending = stopped.Waveform.Signals.Single(signal => signal.Name.Contains("ascending", StringComparison.Ordinal));
        var descending = stopped.Waveform.Signals.Single(signal => signal.Name.Contains("descending", StringComparison.Ordinal));
        Check(ascending.BitIndexAt(0) == 0 && ascending.BitIndexAt(3) == 3 &&
            descending.BitIndexAt(0) == 7 && descending.BitIndexAt(3) == 4, "升序与非零起点降序总线保留声明位号");
        var low = ascending.GetBitTrace(3);
        var high = descending.GetBitTrace(7);
        Check(low.Count == 3 && low.ValueAt(0) == "0" && low.ValueAt(1) == "1" && low.ValueAt(2) == "0" &&
            low.TickAt(1) == 20_000 && low.TickAt(2) == 100_000, "低位只包含自身跳变");
        Check(high.Count == 4 && high.TickAt(1) == 50_000 && high.ValueAt(1) == "x" &&
            high.TickAt(2) == 100_000 && high.ValueAt(2) == "z", "高位独立保留 X、Z 和原始边沿");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)

        {
            throw new InvalidOperationException(message);
        }
        Console.WriteLine("PASS " + message);
    }
}
