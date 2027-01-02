using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

internal static class IcarusIsolationChecks
{
    internal static async Task RunAsync(string runtime, string output)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }
        // VVP 使用 ANSI 文件名。外部对照路径限 ASCII，避免把编码错误计为读取被拒。
        if (Directory.Exists(output) || output.Any(c => !char.IsAscii(c)))

        {
            throw new ArgumentException("请指定尚不存在的英文输出路径。工程和工具运行目录会包含中文、空格。");
        }
        var data = Path.Combine(output, "私有 目录");
        var project = Path.Combine(output, "中文 仿真工程");
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        Directory.CreateDirectory(Path.Combine(project, "logic"));
        var marker = Path.Combine(output, "private.txt");
        await File.WriteAllTextAsync(marker, "outside");
        var manifest = new ProjectManifest(1, "示例", "studiox.ag32", "1.0.0", new string('a', 64),
            "AG32VF303CCT6", "logic", "agm.agrv", "1.0.0", "agrv-gcc-11.1.0",
            Logic: new("AGRV2KL48", "logic/user_logic.v", "logic/pins.ve"));
        await JsonStore.WriteAsync(Path.Combine(project, ".studiox/project.json"), manifest);
        var editor = new HdlEditorAnalysis(catalog);
        const string source = "logic/user_logic.v";
        const string header = "logic/math.vh";
        const string text = "`include \"math.vh\"\nmodule user_logic(input x, output y); assign y= `INVERT x; endmodule";
        await File.WriteAllTextAsync(Path.Combine(project, source), text);
        await File.WriteAllTextAsync(Path.Combine(project, header), "`define INVERT ~");
        var snapshot = await editor.CaptureAsync(project, source, text, new Dictionary<string, string>(), default);
        var analysis = await editor.AnalyzeAsync(snapshot, header, default);
        Check(analysis.Complete && !analysis.Findings.Any(f => !f.Warning), "识别当前引用的头文件");
        var broken = new Dictionary<string, string>(snapshot.Files) { [source] = text.Replace("assign y=", "assign =") };
        var error = await editor.AnalyzeAsync(snapshot with
        {
            Files = broken
        }, source, default);
        Check(error.Findings.Any(f => f.Path == source && f.Line == 2 && !f.Warning), "定位草稿中的语法错误");
        var bench = Path.Combine(project, "tb.v");
        await File.WriteAllTextAsync(bench, $"""
            `timescale 1ns/1ps
            module bench;
              reg flag=0; wire y; integer f;
              user_logic dut(flag,y);
              initial begin
                f=$fopen("source/tb.v","r");
                if(f==0) $fatal(1,"snapshot read denied");
                $fclose(f);
                f=$fopen("{marker.Replace('\\', '/')}","r");
                if(f!=0) $fatal(1,"outside read allowed");
                f=$fopen("{marker.Replace('\\', '/')}","w");
                if(f!=0) $fatal(1,"outside write allowed");
                f=$fopen("isolated-work.txt","w");
                if(f==0) $fatal(1,"private write denied");
                $fclose(f);
                #1; if(y!==1) $fatal(1,"wrong output"); flag=1;
                #10; $display("TESTBENCH_OK"); $finish;
              end
            endmodule
            """);
        var simulation = new HdlSimulationEngine(catalog);
        var settings = new HdlSimulationSettings(1, [source], ["logic"], [], "tb.v", "bench", 100, 10);
        Check((await simulation.ListWaveformSignalsAsync(project, settings)).Contains("flag"), "提取仿真信号");
        var result = await simulation.RunAsync(project, settings);
        var run = Path.GetDirectoryName(result.LogPath)!;
        Check(result.Waveform.Signals.Length > 1 && File.Exists(Path.Combine(run, "simulation.vvp")) &&
            File.Exists(result.VcdPath) && await simulation.IsCurrentAsync(result) &&
            result.StopLocation is { File: "tb.v", Task: "$finish" } && File.ReadAllText(result.LogPath).Contains("TESTBENCH_OK"),
            "VVP 断言、波形、日志、停止位置及输入指纹");
        Check(File.ReadAllText(marker) == "outside" && !File.Exists(Path.Combine(run, "isolated-work.txt")),
            "VVP 能读取快照并写入私有文件，拒绝外部读写，临时文件不随波形发布");
        await File.WriteAllTextAsync(bench, "`timescale 1ns/1ps\nmodule bench; initial forever #1; endmodule");
        try
        {
            await simulation.RunAsync(project, settings with
            {
                DurationNanoseconds = 3_600_000_000_000,
                TimeoutSeconds = 1
            });
            throw new InvalidOperationException("仿真未超时");
        }
        catch (StudioXException e) when (e.Code == "HDL_SIM_TIMEOUT")
        {
            Check(!Directory.EnumerateFileSystemEntries(Path.Combine(data, "tool-sessions")).Any(), "超时后回收会话");
        }
    }

    private static void Check(bool success, string message)
    {
        if (!success)
        {
            throw new InvalidOperationException(message);
        }
        Console.WriteLine("PASS " + message);
    }
}
