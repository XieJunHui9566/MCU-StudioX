using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;
using StudioX.Packages;
using static StudioX.Engine.Ag32SoftIpKind;

internal static class SoftIpChecks
{
    internal static async Task RunAsync(string tools, string directory, string archive, bool build)
    {
        var output = Path.GetFullPath(directory);
        if (Directory.Exists(output))
        {
            throw new IOException("Use a new validation directory.");
        }
        Directory.CreateDirectory(output);
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        var catalog = new ToolsetCatalog(Path.GetFullPath(tools));
        var planner = new Ag32PinPlanService(catalog);
        var root = Path.Combine(output, "软IP互联");
        await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "ip_test", root, enableAg32Logic: true);
        var top = Path.Combine(root, "logic/user_logic.v");
        var original = await File.ReadAllTextAsync(top);
        var snap = await planner.ReadAsync(root);
        Ag32SoftIp[] ips = [
            new("key", Sync, "MCU", 2, "local"),
            new("filter", Debounce, "key.out", 4, "status.0"),
            new("event1", Edge, "filter.out", 1, "status.1"),
            new("regs", Registers, "AHB", 2, "local")
        ];
        void Reject(params Ag32SoftIp[] invalid)
        {
            try
            {
                Ag32PinPlanService.PreviewSoftIp(snap, [], invalid);
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP")
            {
                return;
            }
            throw new InvalidOperationException("Accepted invalid IP");
        }
        Reject([.. ips, ips[3] with { Name = "other" }]);
        Reject([.. ips, ips[1] with { Name = "dup" }]);
        Reject(ips[0] with
        {
            Source = "key.out"
        });
        Reject(ips[0] with
        {
            Source = "regs.1.32"
        }, ips[3]);
        Reject(ips[0] with
        {
            Parameter = 1
        });
        Reject(ips[1] with
        {
            Source = "PAD",
            Target = "gpio"
        });
        var preview = Ag32PinPlanService.PreviewSoftIp(snap, [], ips);
        var existing = snap.Interconnect!;
        snap = snap with
        {
            Interconnect = existing with
            {
                SystemPorts = [.. existing.SystemPorts, "mem_ahb_htrans"]
            }
        };
        Reject(ips);
        snap = snap with
        {
            Interconnect = existing
        };
        var external = Ag32PinPlanService.PreviewSoftIp(snap, [], [ips[0] with { Source = "PAD" }, ips[1], ips[2], ips[3]]);
        Check(external.Links.Length == 0 && external.Verilog.Contains("input wire ip_key_in"), "PAD does not consume GPIO");
        var fromWord = Ag32PinPlanService.PreviewSoftIp(snap, [], [ips[0] with { Source = "regs.1.31" }, ips[1], ips[2], ips[3]]);
        Check(fromWord.Links.Length == 0 && fromWord.Verilog.Contains(".din(sx_ip_regs_words[63])"), "AHB bit routing");
        var conflict = original.Replace("endmodule", "    wire sx_ip_key_out;\nendmodule");
        await File.WriteAllTextAsync(top, conflict);
        try
        {
            await planner.ApplyInterconnectAsync(root, await planner.ReadAsync(root), [], ips: ips);
            throw new InvalidOperationException("Allowed duplicate wire.");
        }
        catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP")
        {
            Check(await File.ReadAllTextAsync(top) == conflict, "preserve manual declaration on conflict");
        }
        await File.WriteAllTextAsync(top, original);
        await planner.ApplyInterconnectAsync(root, await planner.ReadAsync(root), [], ips: [ips[0] with { Source = "PAD", Target = "gpio" }]);
        var missing = await new Ag32NativeBuildService(catalog).BuildAsync(root);
        Check(!missing.Success && missing.Log.Contains("尚未绑定封装脚"), "unbound physical input blocks build");
        var pad = await planner.ReadAsync(root);
        await planner.ApplyInterconnectAsync(root, pad, pad.Interconnect!.Links, ips: []);
        snap = await planner.ReadAsync(root);
        await planner.ApplyInterconnectAsync(root, snap, [], ips: ips);
        var saved = await planner.ReadAsync(root);
        Check(saved.Interconnect!.Ips.SequenceEqual(ips) && saved.Interconnect.Links.SequenceEqual(preview.Links), "roundtrip");
        var generated = await File.ReadAllTextAsync(top);
        Check((await File.ReadAllTextAsync(Path.Combine(root, Ag32SystemSupport.HeaderPath))).Contains(preview.Header), "C preview");
        await File.WriteAllTextAsync(top, generated.Replace("STAGES(2)", "STAGES(3)"));
        Check(!(await planner.ReadAsync(root)).CanEdit, "guard generated regions");
        await File.WriteAllTextAsync(top, generated);
        await planner.ApplyInterconnectAsync(root, saved, saved.Interconnect.Links, ips: []);
        Check(await File.ReadAllTextAsync(top) == original, "remove and preserve user code");
        await planner.ApplyInterconnectAsync(root, await planner.ReadAsync(root), [], ips: ips);
        var main = Path.Combine(root, "src/main.c");
        var source = (await File.ReadAllTextAsync(main)).ReplaceLineEndings("\n");
        await File.WriteAllTextAsync(main, source.Replace("int main(void)", "volatile uint32_t events, readback;\nint main(void)")
            .Replace("    while (1)\n    {\n    }", """
                    uint32_t word;
                    SX_regs_Write(1u, 0x13579BDFu);
                    if (SX_regs_Read(1u, &word)) readback = word;
                    SX_key_Drive(1u);
                    while (1)
                    {
                        if (SX_event1_Read()) {
                            ++events;
                            SX_event1_Clear();
                        }
                    }
                """));
        Check((await File.ReadAllTextAsync(main)).Contains("SX_event1_Clear();"), "exercise generated drivers");
        var boundaries = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "signal-boundaries.v"));
        await File.WriteAllTextAsync(Path.Combine(root, "sim/tb_user_logic.v"), Bench + "\n" + boundaries);
        var engine = new HdlSimulationEngine(catalog);
        var options = (await engine.ReadSettingsAsync(root)) with
        {
            TestbenchTop = "tb_user_logic",
            DurationNanoseconds = 50_000
        };
        await engine.SaveSettingsAsync(root, options);
        var simulation = await engine.RunAsync(root, options);
        Check((await File.ReadAllTextAsync(simulation.LogPath)).Contains("SOFT_IP_OK"),
            "AHB transfers, synchronizer latency, filter boundaries and event priority");
        if (!build)
        {
            return;
        }
        // Compile the same 5 ms chain as the UI example. Keep the fast RTL fixture for interactive experiments.
        var full = Path.Combine(output, "按键与寄存器");
        await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "key_ip", full, enableAg32Logic: true);
        ips[1] = ips[1] with
        {
            Parameter = 1000000
        };
        await planner.ApplyInterconnectAsync(full, await planner.ReadAsync(full), [], ips: ips);
        File.Copy(main, Path.Combine(full, "src/main.c"), true);
        var result = await new BuildService(catalog).BuildAsync(full);
        await File.WriteAllTextAsync(Path.Combine(output, "joint.log"), result.Log);
        await LongWindowAsync(pack, catalog, planner, output);
        Check(result.Success && result.Log.Contains("片内逻辑时序"), "MCU + FPGA joint build");
    }

    private static async Task LongWindowAsync(InstalledPack pack, ToolsetCatalog catalog, Ag32PinPlanService planner, string output)
    {
        var root = Path.Combine(output, "按键消抖");
        await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "gpio_ip", root, enableAg32Logic: true);
        var snap = await planner.ReadAsync(root);
        Ag32SoftIp[] ips = [
            new("key", Sync, "MCU", 3, "local"),
            new("filter", Debounce, "key.out", 1000000, "gpio"),
            new("event1", Edge, "filter.out", 3, "gpio")
        ];
        await planner.ApplyInterconnectAsync(root, snap, [], ips: ips);
        var main = Path.Combine(root, "src/main.c");
        var source = (await File.ReadAllTextAsync(main)).ReplaceLineEndings("\n");
        await File.WriteAllTextAsync(main, source.Replace("int main(void)", "volatile uint32_t events;\nint main(void)")
            .Replace("    while (1)\n    {\n    }", """
                    SX_key_Drive(1u);
                    while (1)
                    {
                        if (SX_event1_Read()) {
                            ++events;
                            SX_event1_Clear();
                            SX_key_Drive(!SX_filter_Read());
                        }
                    }
                """));
        await File.WriteAllTextAsync(Path.Combine(root, "sim/tb_user_logic.v"), """
            `timescale 1ns/1ps
            module tb_user_logic;
                reg clk=0, key=0, resetn=0, clear=0;
                wire stable, pending;
                always #2.5 clk = ~clk;
                user_logic dut(.sys_clock(clk), .resetn(resetn), .stop(1'b0), .bus_clock(clk),
                    .ip_key_in(key), .ip_filter_out(stable), .ip_event1_out(pending), .ip_event1_ack(clear));
                task tick; input integer n; begin repeat(n) @(negedge clk); end endtask
                initial begin
                    tick(3); resetn=1; key=1; tick(500); key=0; tick(10);
                    key=1; tick(3); tick(999999);
                    if ({stable,pending} !== 2'b00) $fatal(1,"early filter");
                    tick(1); if ({stable,pending} !== 2'b10) $fatal(1,"sample 1000000");
                    tick(1); if (pending !== 1) $fatal(1,"edge");
                    clear=1; tick(1); clear=0;
                    if (pending !== 0) $fatal(1,"clear");
                    $display("LONG_WINDOW_OK"); $finish;
                end
            endmodule
            """);
        var sim = new HdlSimulationEngine(catalog);
        var settings = (await sim.ReadSettingsAsync(root)) with
        {
            DurationNanoseconds = 5100000,
            CaptureStartNanoseconds = 5002000
        };
        await sim.SaveSettingsAsync(root, settings);
        var wave = await sim.RunAsync(root, settings);
        Check((await File.ReadAllTextAsync(wave.LogPath)).Contains("LONG_WINDOW_OK"), "million-sample threshold");
        var result = await new BuildService(catalog).BuildAsync(root);
        await File.WriteAllTextAsync(Path.Combine(output, "gpio.log"), result.Log);
        Check(result.Success && result.Log.Contains("片内逻辑时序"), "5 ms GPIO joint build");
    }

    private static void Check(bool valid, string message)
    {
        if (!valid)
        {
            throw new InvalidOperationException(message);
        }
        Console.WriteLine("PASS " + message);
    }

    private const string Bench = """
        `timescale 1ns/1ps
        module tb_user_logic;
            reg clk=0, resetn=0, key=0;
            always #2.5 clk = ~clk;
            wire [5:0] checked_windows;
            // Cross both counter implementations and the next nibble boundary.
            signal_boundary #(1,2,1) w1(clk,checked_windows[0]);
            signal_boundary #(2,3,2) w2(clk,checked_windows[1]);
            signal_boundary #(64,2,3) w64(clk,checked_windows[2]);
            signal_boundary #(65,3,1) w65(clk,checked_windows[3]);
            signal_boundary #(256,2,2) w256(clk,checked_windows[4]);
            signal_boundary #(257,3,3) w257(clk,checked_windows[5]);
            reg [1:0] trans=0;
            reg grant=1, wr=0;
            reg [2:0] size=2;
            reg [31:0] addr=0, data=0;
            wire [31:0] rd;
            wire ready,err;
            localparam BASE=32'h60010000;
            user_logic dut(.sys_clock(clk), .resetn(resetn), .stop(1'b0), .bus_clock(clk),
                .ip_key_in(key), .mem_ahb_htrans(trans), .mem_ahb_hwrite(wr), .mem_ahb_haddr(addr),
                .mem_ahb_hready(ready && grant), .mem_ahb_hsize(size), .mem_ahb_hwdata(data),
                .mem_ahb_hrdata(rd), .mem_ahb_hreadyout(ready), .mem_ahb_hresp(err));
            task tick; input integer n; begin repeat(n) @(negedge clk); end endtask
            task transfer;
                input write_en;
                input [31:0] offset, value;
                input illegal;
                begin
                    if (ready !== 1) $fatal(1,"ready before address");
                    addr=BASE+offset; wr=write_en; trans=2; data=~value; tick(1);
                    addr=0; trans=0; wr=0; data=value;
                    if (ready !== 0) $fatal(1,"wait cycle");
                    tick(3);
                    if ({ready,err} !== {1'b0,illegal}) $fatal(1,"first error response");
                    tick(1);
                    if ({ready,err} !== {1'b1,illegal}) $fatal(1,"completion");
                    if (!write_en && !illegal && rd !== value) $fatal(1,"offset=%h exp=%h got=%h",offset,value,rd);
                end
            endtask
            initial begin
                tick(3); resetn=1; tick(1);
                key=1; tick(1); if(dut.sx_ip_key_out !== 0) $fatal(1,"early sync");
                tick(1); if(dut.sx_ip_key_out !== 1) $fatal(1,"sync");
                key=0; tick(4); if(dut.sx_ip_filter_out !== 0) $fatal(1,"bounce");
                key=1; tick(5); if(dut.sx_ip_filter_out !== 0) $fatal(1,"early change");
                tick(1); if(dut.sx_ip_filter_out !== 1) $fatal(1,"threshold");
                tick(1); if(dut.sx_ip_event1_pulse !== 1) $fatal(1,"pulse");
                tick(1); if(dut.sx_ip_event1_pulse !== 0) $fatal(1,"pulse width");
                transfer(0,16,3,0); transfer(1,16,2,0); transfer(0,16,1,0);
                trans=1; tick(2); grant=0; trans=2; tick(2);
                if (ready !== 1) $fatal(1,"BUSY or stalled");
                trans=0; grant=1;
                transfer(1,0,32'h5aa5dead,0); transfer(1,4,32'habcd9876,0);
                transfer(1,2,32'hffff,1); transfer(1,8,23,1); transfer(1,32'h10000,23,1);
                size=1; transfer(1,0,24,1); size=2;
                transfer(0,4,32'habcd9876,0); transfer(0,0,32'h5aa5dead,0);
                key=0; tick(8); transfer(0,16,0,0);
                key=1; tick(2); transfer(1,16,2,0); transfer(0,16,3,0);
                resetn=0; key=0; tick(2); resetn=1;
                transfer(0,0,0,0); transfer(0,16,0,0);
                // Offer the next address throughout the write's data phase.
                // HREADY must prevent duplicate sampling while the bank waits.
                trans=2; wr=1; addr=BASE; tick(1);
                wr=0; data=32'ha55a1234;
                tick(4); if ({ready,err}!==2'b10) $fatal(1,"pipelined write");
                tick(1); trans=0; data=0;
                if (ready!==0) $fatal(1,"next address lost");
                tick(4);
                if ({ready,err,rd}!=={2'b10,32'ha55a1234}) $fatal(1,"pipelined read");
                trans=2; wr=1; addr=BASE+4; tick(1);
                trans=0; wr=0; data=32'hffffffff; tick(2);
                resetn=0; tick(1); resetn=1; tick(2);
                transfer(0,4,0,0);
                wait (&checked_windows);
                $display("SOFT_IP_OK"); $finish;
            end
        endmodule
        """;
}
