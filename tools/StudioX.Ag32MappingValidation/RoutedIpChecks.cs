using System.Text;
using System.Text.RegularExpressions;
using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

/// <summary>在隔离目录用已锁定的厂商单元模型复查默认示例，检查布线后的端口波形和双向 DQ 回读。</summary>
internal static class RoutedIpChecks
{
    public static async Task RunAsync(string tools, string project)
    {
        var catalog = new ToolsetCatalog(Path.GetFullPath(tools));
        var root = Path.GetFullPath(project);
        var mapping = (await ProjectService.ReadAsync(root)).PinMapping!;
        var vendor = await catalog.ResolveAsync(mapping.ToolsetId, mapping.ToolsetVersion, mapping.CompilerId, default);
        var cells = Path.Combine(vendor.ResourceDirectory("supra"), "etc/arch/rodinia");
        var netlist = Path.Combine(root, ".build/ag32-logic/latest/pins_routed.v");
        var routed = await File.ReadAllTextAsync(netlist);
        var wire = routed.Contains("ip_sensor_dq");
        var power = routed.Contains("ip_sensor_spu");
        var serial = routed.Contains("ip_line_de");
        var fabric = wire && serial && routed.Contains("ip_axis_a0") && routed.Contains("ip_drive_high");
        var benchPath = Path.Combine(root, "sim/tb_user_logic.v");
        var bench = File.Exists(benchPath) ? await File.ReadAllTextAsync(benchPath) : "";
        var wide = fabric && bench.StartsWith("`define WIDE");
        var open = bench.Contains("module tb_open;");
        var interlock = bench.Contains("module tb_interlock;");
        var gpio = open && bench.StartsWith("`define GPIO_MULTI");
        using var work = new ToolWorkspace();
        var dir = work.DirectoryPath;
        Directory.CreateDirectory(Path.Combine(dir, ".studiox"));
        File.Copy(Path.Combine(root, ".studiox/project.json"), Path.Combine(dir, ".studiox/project.json"));
        File.Copy(netlist, Path.Combine(dir, "routed.v"));
        var fixture = interlock ? "interlock.v" : open ? "open.v" : fabric ? "fabric.v" : wire ? "onewire.v" : "routed.v";
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", fixture), Path.Combine(dir, "tb.v"));
        if (gpio)
        {
            var plan = (await new Ag32PinPlanService(catalog).ReadAsync(root)).Interconnect!;
            var fixturePath = Path.Combine(dir, "tb.v");
            var tb = await File.ReadAllTextAsync(fixturePath);
            string Bank(string port)
            {
                var link = plan.Links.Single(l => l.Port.Name == "ip_meter_" + port);
                if (!Regex.IsMatch(link.Bank, @"^GPIO\d+$") || link.Offset != 0)
                {
                    throw new InvalidOperationException(link.Gpio);
                }
                return "dut.rv32." + link.Bank.ToLowerInvariant() + "_io_";
            }
            var pins = new StringBuilder($"assign peak = {Bank("peak")}in;\nwire [7:0] valid_bus = {{7'b0, valid}};\ninitial begin\n");
            foreach (var which in new[] { "a", "b", "valid" })
            {
                var bank = Bank(which);
                pins.AppendLine($"force {bank}out_data = {(which == "valid" ? "valid_bus" : which)};");
                pins.AppendLine($"force {bank}out_en = 8'hff;");
            }
            pins.AppendLine("end");
            pins.AppendLine($"always @(negedge clk) if (valid && rst && ({Bank("valid")}in[0] === 1'b1)) begin");
            pins.AppendLine($"    if ({Bank("a")}in !== a || {Bank("b")}in !== b) $fatal(1, \"GPIO input mismatch\");");
            await File.WriteAllTextAsync(fixturePath, tb.Replace("// GPIO_ROUTE", pins.AppendLine("end").ToString()));
        }
        // 只载入网表所用的单元。测试台负责驱动 CPU 和时钟边界，跳过需要
        // SystemVerilog semaphore 的 MCU 行为模型和模拟 PLL 启动过程。
        var library = await File.ReadAllTextAsync(Path.Combine(cells, "alta_sim.v"));
        var models = new StringBuilder("`timescale 1ns/10ps\n`define ALTA_SIM\n`define TRI0 tri0\n`define TRI1 tri1\n");
        foreach (Match m in Regex.Matches(library, @"(?ms)^module (alta_\w+)\b.*?^endmodule\b"))
        {
            var name = m.Groups[1].Value;
            if (name is "alta_rv32" or "alta_pllve" or "alta_gclksw")

            {
                models.AppendLine(m.Value[..m.Value.IndexOf("`ifdef ALTA_SIM", StringComparison.Ordinal)] + "endmodule");
            }
            else if (name is "alta_bram9k" or "alta_dff_stall" or "alta_bram_pulse_generator" or "alta_slice" or "alta_rio" or "alta_io" or "alta_srff" or "alta_io_gclk" or "alta_dff" or
                "alta_gclkgen" or "alta_syncctrl" or "alta_asyncctrl" or "alta_clkenctrl" or "alta_clkenctrl_rst")

            {
                models.AppendLine(m.Value);
            }
        }
        await File.WriteAllTextAsync(Path.Combine(dir, "cells.v"), models.ToString());
        var settings = new HdlSimulationSettings(1, ["cells.v", "routed.v"], [],
            power ? ["ROUTED", "POWER"] : wire ? ["ROUTED"] : serial ? ["SERIAL"] :
                routed.Contains("ip_drive3_high") ? ["TEST_THREE"] : [],
            "tb.v", wire ? "tb_wire" : "tb_routed", wire ? 4_100_000 : 300_000)
        {
            WaveformSignals = wire ? ["dq", "device_low", "rd"] : ["a", "b", "rd"]
        };
        if (fabric)
        {
            var defines = new List<string> { "ROUTED" };
            if (wide)
            {
                defines.Add("WIDE");
            }
            if (bench.Contains("`define FABRIC_STORE"))
            {
                defines.Add("FABRIC_STORE");
            }
            settings = new HdlSimulationSettings(1, ["cells.v", "routed.v"], [], [.. defines],
                "tb.v", "tb_fabric", defines.Contains("FABRIC_STORE") ? FabricChecks.StoreDurationNs : 100_000, 240)
            {
                WaveformSignals = ["key", "rd", "ready", "cs", "spu", "rx", "tx", "de", "dq"]
            };
        }
        if (open)

        {
            settings = new HdlSimulationSettings(1, ["cells.v", "routed.v"], [],
                            bench.StartsWith("`define FRAME") ? ["ROUTED", "FRAME", "NO_IRQ"] :
                            bench.StartsWith("`define CATALOG") ? ["ROUTED", "CATALOG"] :
                            bench.StartsWith("`define CONTRACT") ? ["ROUTED", "CONTRACT"] :
                            bench.StartsWith("`define HYBRID_V3") ? ["ROUTED", "HYBRID_V3"] :
                            bench.StartsWith("`define HYBRID") ? ["ROUTED", "HYBRID"] :
                            bench.StartsWith("`define LOGIC_ONLY") ? ["ROUTED", "LOGIC_ONLY", "NO_IRQ"] :
                            bench.StartsWith("`define MIXED") ? ["ROUTED", "MIXED"] :
                            bench.StartsWith("`define SHARED") ? ["ROUTED", "SHARED"] :
                            bench.StartsWith("`define FULL_BANK") ? ["ROUTED", "FULL_BANK", "NO_IRQ"] :
                            bench.StartsWith("`define SPARSE") ? ["ROUTED", "SPARSE", "NO_IRQ"] :
                            gpio ? ["ROUTED", "GPIO_MULTI", "NO_IRQ"] : bench.StartsWith("`define MULTI") ? ["ROUTED", "MULTI"] :
                                bench.StartsWith("`define NO_IRQ") ? ["ROUTED", "NO_IRQ"] : ["ROUTED"],
                            "tb.v", "tb_open", 20000)
            {
                WaveformSignals = ["irq", "addr", "rd", "ready", "err"]
            };
        }
        if (interlock)

        {
            settings = new HdlSimulationSettings(1, ["cells.v", "routed.v"], [],
                            bench.StartsWith("`define EIGHT") ? ["ROUTED", "EIGHT"] : ["ROUTED"],
                            "tb.v", "tb_interlock", 20000)
            {
                WaveformSignals = ["a", "b", "cs", "mosi", "sck", "rd"]
            };
        }
        var simulation = await new HdlSimulationEngine(catalog).RunAsync(dir, settings);
        var log = await File.ReadAllTextAsync(simulation.LogPath);
        var marker = interlock ? "INTERLOCK_OK" : open ? "OPEN_IP_OK" : fabric ? "FABRIC_OK" : wire ? "WIRE_IP_OK" : "ROUTED_IP_OK";
        if (simulation.ReachedTimeLimit || !log.Contains(marker))
        {
            throw new InvalidOperationException(log);
        }
        Console.WriteLine("PASS routed output simulation " + (interlock ? "interlock + SPI router" :
            open ? "open IP + AHB" : fabric ? "nine IPs" : wire ? "1-Wire" : serial ? "UART + SPI" : "PWM"));
    }
}
