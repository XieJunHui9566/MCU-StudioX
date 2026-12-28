using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

internal static class SignalIpChecks
{
    internal static async Task RunAsync(ToolsetCatalog catalog, Ag32PinPlanService planner, Ag32PinPlanSnapshot snap, string root)
    {
        var path = Path.Combine("examples", "ag32-soft-ip");
        var package = await Ag32IpPackage.ImportAsync(Path.Combine(path, "mux4", "ip.json"));
        var layout = package.Layout!;
        var config = layout.Defaults() with
        {
            Targets = ["gpio"]
        };
        var mux = new Ag32SoftIp("route", Ag32SoftIpKind.Open, "ports", 0, "local") { Package = package, Settings = config };
        var preview = Ag32PinPlanService.PreviewSoftIp(snap, [], [mux]);
        OpenIpChecks.Check(!layout.HasRegisterWindow && !mux.OwnsWord && preview.Registers == "" &&
            !preview.Verilog.Contains("mem_ahb") && !preview.Header.Contains("SX_route_BASE") &&
            preview.Header.Contains("SX_route_Drive_sel") && preview.Header.Contains("SX_route_Sample_y") &&
            preview.Estimate == new Ag32IpEstimate(14, 0, 0), "GPIO and budget without AHB");

        // 满配 16 字时，新实例既不能扩容，也不能移动原窗口或占据其空洞。
        var frame = await Ag32IpPackage.ImportAsync(Path.Combine(path, "atomic_outputs", "ip.json"));
        var bank = new Ag32SoftIp("regs", Ag32SoftIpKind.Registers, "AHB", 1, "local");
        OpenIpChecks.Check(frame.Layout!.TryBind(bank, [bank], out var settings, out var full) && full.Parameter == 16, "full AHB");
        var owner = new Ag32SoftIp("frame", Ag32SoftIpKind.Open, "ports", 0, "local") { Package = frame, Settings = settings };
        OpenIpChecks.Check(layout.TryBind(full, [owner, full], out var bound, out var same) &&
            same == full && bound.Words.IsEmpty && bound.WindowOffset == null && !bound.Locked, "bank unchanged");
        var chain = mux with
        {
            Settings = config with
            {
                Values = [8],
                Sources = ["frame.out0", "frame.out1", "frame.out2", "frame.out3", "MCU", "MCU"]
            }
        };
        var mixed = Ag32PinPlanService.PreviewSoftIp(snap, [], [owner, chain, full]);
        OpenIpChecks.Check(mixed.Registers == Ag32PinPlanService.PreviewSoftIp(snap, [], [owner, full]).Registers &&
            mixed.Verilog.Contains(".a(sx_ip_frame_out0)"), "named links without register changes");

        static void Reject(Action test)
        {
            try
            {
                test();
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP")
            {
                return;
            }
            throw new InvalidDataException("Invalid signal package accepted");
        }
        void Invalid(Ag32SoftIp invalid) => Reject(() => Ag32PinPlanService.PreviewSoftIp(snap, [], [invalid]));
        Invalid(mux with
        {
            Settings = config with
            {
                WindowOffset = 0
            }
        });
        Invalid(mux with
        {
            Settings = config with
            {
                Locked = true
            }
        });
        Invalid(mux with
        {
            Settings = config with
            {
                Words = [0]
            }
        });
        Invalid(mux with
        {
            Settings = config with
            {
                Sources = config.Sources.SetItem(0, "route.y")
            }
        });
        Invalid(mux with
        {
            Package = package with
            {
                Driver = frame.Driver
            }
        });
        Invalid(mux with
        {
            Package = package with
            {
                Bench = null
            }
        });
        Invalid(mux with
        {
            Package = package with
            {
                Bench = package.Bench!.Replace("$fatal(", "/* $fatal( */ $display(")
            }
        });
        Invalid(mux with
        {
            Package = package with
            {
                Bench = package.Bench!.Replace("$finish;", "// $finish;")
            }
        });
        Invalid(mux with
        {
            Package = package with
            {
                Layout = layout with
                {
                    WindowBytes = 4
                }
            }
        });
        Invalid(mux with
        {
            Package = package with
            {
                Layout = layout with
                {
                    Outputs = [new("y", new(1)) { Interrupt = true }]
                }
            }
        });
        Reject(() => Ag32IpLayout.MoveWindow([owner, chain, full], 1, null));
        Reject(() => Ag32PinPlanService.PreviewSoftIp(snap, [], [owner with { Package = frame with { Driver = null } }, full]));
        OpenIpChecks.Check(true, "stale addresses, cycles, drivers, missing bench and invalid IRQ rejected");
        // 仅最大位宽失败，必须报告触发参数和原始诊断，不能只跑默认值。
        var broken = package with
        {
            Bench = package.Bench!.Replace("$finish;", "if (W == 8) $fatal(1, \"width sentinel\"); $finish;")
        };
        try
        {
            await Ag32IpSelfTest.CheckPackageAsync(catalog, root, broken);
            throw new InvalidDataException("Boundary failure accepted");
        }
        catch (StudioXException ex) when (ex.Message.Contains("WIDTH=8") && ex.Message.Contains("width sentinel"))
        {
            OpenIpChecks.Check(true, "maximum-width error preserved after PASS marker");
        }
        await planner.ApplyInterconnectAsync(root, snap, [], ips: [mux]);
        var saved = await planner.ReadAsync(root);
        OpenIpChecks.Check(saved.CanEdit && saved.Interconnect!.Ips.SequenceEqual([mux]) &&
            !saved.Interconnect.NeedsIpRefresh && saved.Interconnect.Links.Sum(l => l.Width) == 23, "signal snapshot roundtrip");
        var main = Path.Combine(root, "src/main.c");
        var source = await File.ReadAllTextAsync(main);
        await File.WriteAllTextAsync(main, source[..source.IndexOf("int main(void)", StringComparison.Ordinal)] + """
            _Static_assert(SX_route_WIDTH_y == 4u, "route width");
            int main(void)
            {
                SX_route_Drive_a(5u);
                SX_route_Drive_sel(0u);
                SX_route_Drive_enable(1u);
                while (1) { (void)SX_route_Sample_y(); }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "sim/tb_user_logic.v"), """
            `timescale 1ns/1ps
            module tb_signal;
                reg clk=0, rst=0, en=1;
                reg [1:0] sel=0;
                wire [3:0] y;
                always #2.5 clk=~clk;
                user_logic dut(.sys_clock(clk), .resetn(rst), .stop(1'b0),
                    .ip_route_a(4'd1), .ip_route_b(4'd2), .ip_route_c(4'd4), .ip_route_d(4'd8),
                    .ip_route_sel(sel), .ip_route_enable(en), .ip_route_y(y));
                integer i;
                initial begin
                    repeat (4) @(negedge clk);
                    if (y !== 0) $fatal(1,"reset");
                    rst=1;
                    for (i=0;i<4;i=i+1) begin
                        sel=i; @(negedge clk);
                        if (y !== (1<<i)) $fatal(1,"route %d",i);
                    end
                    en=0; @(negedge clk);
                    if (y !== 0) $fatal(1,"disable");
                    $display("SIGNAL_OK");
                    $finish;
                end
            endmodule
            """);
        var engine = new HdlSimulationEngine(catalog);
        var options = (await engine.ReadSettingsAsync(root)) with
        {
            TestbenchTop = "tb_signal",
            DurationNanoseconds = 200,
            WaveformSignals = ["sel", "y"]
        };
        await engine.SaveSettingsAsync(root, options);
        var sim = await engine.RunAsync(root, options);
        OpenIpChecks.Check((await File.ReadAllTextAsync(sim.LogPath)).Contains("SIGNAL_OK"), "GPIO RTL routing and disable");
    }
}
