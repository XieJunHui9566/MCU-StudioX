using StudioX.Engine;
using StudioX.Engine.Hdl;

internal static class WaveformChecks
{
    internal static async Task RunAsync(string repository, string output, string original)
    {
        var root = Path.Combine(output, "waveform-fixture");
        Directory.CreateDirectory(Path.Combine(root, ".studiox"));
        File.Copy(Path.Combine(original, ".studiox/project.json"), Path.Combine(root, ".studiox/project.json"), true);
        var vcd = Path.Combine(output, "aliases.vcd");
        var header = string.Join("\n", Enumerable.Range(0, 3000).Select(i => $"$var wire 4 ! bus{i} [3:0] $end"));
        await File.WriteAllTextAsync(vcd, header + "\n$enddefinitions $end\n#0\nb1" + new string(' ', 140000) +
            "!\n#1\nb1010 !\nb1 !\n#2\nb10XZ !\n");
        var aliases = VcdReader.Read(vcd).Signals;
        Check(aliases.Length == 3000 && ReferenceEquals(aliases[0].Changes, aliases[^1].Changes) &&
            aliases[0].Changes.Length == 2 && aliases[0].Changes[0].Value == "1" && aliases[0].Changes[1].Value == "10xz",
            "跨缓冲区、三千别名与同 tick 多次赋值均保留真实边沿");
        try
        {
            VcdReader.Read(vcd, new CancellationToken(true));
            throw new InvalidOperationException("取消的 VCD 读取未被中断");
        }
        catch (OperationCanceledException)
        {
            Check(true, "VCD 索引支持取消");
        }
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
        var window = await engine.RunAsync(root, config with
        {
            CaptureStartNanoseconds = 30
        });
        var recorded = window.Waveform.Signals.Single(signal => signal.Name.Contains("ascending")).GetTrace();
        Check(recorded.TickAt(0) == 30_000 && recorded.ValueAt(0) == "1" && recorded.TickAt(1) == 50_000 &&
            window.Waveform.EndTick == stopped.Waveform.EndTick, "延迟记录保留前序激励后的初值及绝对时刻");
        Check(low.FindEdge(0, true, true) == 20_000 && low.FindEdge(20_000, true, false) == 100_000 &&
            low.FindEdge(100_000, false) == 20_000 && high.FindEdge(0, true, true) is null &&
            low.FindEdge(20_000, false) is null, "极性跳转不会把初始赋值或未知态当作确定边沿");
        Check(HdlWaveValues.TryParseTick("0.125 µs", .001m, 125000, out var tick) && tick == 125000 &&
            !HdlWaveValues.TryParseTick("1 fs", .001m, 125000, out _) &&
            !HdlWaveValues.TryParseTick("126 ns", .001m, 125000, out _) &&
            HdlWaveValues.Format("1x01", 4, HdlWaveValues.Radix.Hex) == "0b1x01" &&
            HdlWaveValues.Format("1", 9, HdlWaveValues.Radix.Hex) == "0x001" &&
            HdlWaveValues.Format(new string('1', 128), 128, HdlWaveValues.Radix.Signed) == "-1" &&
            HdlWaveValues.Format("11111111", 8, HdlWaveValues.Radix.Unsigned) == "255", "时间定位与宽总线进制精度");
        await File.WriteAllTextAsync(Path.Combine(root, "bench.v"), """
            `timescale 1ns/1ps
            module bench;
              reg clk = 0;
              reg [31:0] counter = 0;
              always #1 clk = ~clk;
              always @(posedge clk) counter <= counter + 1;
              initial begin
                #2400000;
                if (counter !== 1200000) $fatal;
                $finish;
              end
            endmodule
            """);
        var dense = await engine.RunAsync(root, config);
        var clock = dense.Waveform.Signals.Single(s => s.Name == "bench.clk").GetTrace();
        var counter = dense.Waveform.Signals.Single(s => s.Width == 32);
        var bytes = new FileInfo(dense.VcdPath).Length;
        Check(bytes > 32 * 1024 * 1024 && clock.Count == 2_400_001 && clock.TickAt(2_400_000) == 2_400_000_000 &&
            counter.Changes.Length == 1_200_001 && Convert.ToInt32(counter.Changes[^1].Value, 2) == 1_200_000 &&
            counter.GetBitTrace(16).TickAt(1) == 131_071_000 && counter.GetBitTrace(31).Count == 1 && counter.GetBitTrace(1).LastChangeAt(2_399_999_000) == 600_000 &&
            counter.GetBitTrace(1).TickAt(600_000) == 2_399_999_000,
            $"真实长仿真 {bytes:N0} B，时钟和计数器共 {clock.Count + counter.Changes.Length:N0} 次记录，末值及位索引准确");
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
