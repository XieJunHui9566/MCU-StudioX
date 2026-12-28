using StudioX.Engine;
using StudioX.Foundation;

internal static class MultiIpChecks
{
    internal static async Task ConfigureGpioAsync(Ag32PinPlanService planner, Ag32PinPlanSnapshot snap, string root)
    {
        var meter = LegacyExamples.PeakExample()[0];
        var bank = new Ag32SoftIp("regs", Ag32SoftIpKind.Registers, "AHB", 1, "local");
        OpenIpChecks.Check(meter.Package!.Layout!.TryBind(bank, [], out var config, out var expanded) &&
            config.Words.SequenceEqual([0, 1, 2]), "auto-assigned GPIO design words");
        meter = meter with
        {
            Settings = config with
            {
                Targets = ["gpio", "local"]
            }
        };
        await planner.ApplyInterconnectAsync(root, snap, [], ips: [expanded, meter]);
        var saved = await planner.ReadAsync(root);
        OpenIpChecks.Check(saved.CanEdit && saved.Interconnect!.Links.Sum(l => l.Width) == 25, "25 GPIO bits");
        var main = Path.Combine(root, "src/main.c");
        var source = (await File.ReadAllTextAsync(main)).ReplaceLineEndings("\n");
        var firmware = source.Replace("    while (1)\n    {\n    }", """
                uint32_t value;
                if (!SX_meter_Write_limit(100u) || !SX_meter_Write_mask(255u)) return 1;
                SX_meter_Drive_a(170u);
                SX_meter_Drive_b(18u);
                SX_meter_Drive_valid(1u);
                while (1)
                {
                    if (SX_meter_Read_hits(&value) && value && SX_meter_Sample_peak() != 170u) return 2;
                }
            """);
        OpenIpChecks.Check(firmware.Contains("SX_meter_Drive_a"), "GPIO C fixture installed");
        await File.WriteAllTextAsync(main, firmware);
    }

    internal static async Task ConfigureAsync(Ag32PinPlanService planner, Ag32PinPlanSnapshot snap, string root, bool chain)
    {
        var sample = LegacyExamples.PeakExample();
        var meter = sample[0];
        var edge = sample[1];
        var bank = sample[2];
        var config = meter.Settings!;
        var package = await Ag32IpPackage.ImportAsync(Path.Combine(AppContext.BaseDirectory, "fixtures/peak_monitor/ip.json"));
        OpenIpChecks.Check(package == meter.Package, "v2 import matches embedded example");
        var settings = package.Layout!.Defaults();
        OpenIpChecks.Check(settings.Values.SequenceEqual([8, 10]) && settings.Words.SequenceEqual([0, 1, 2]), "named defaults");
        var wired = new Ag32SoftIp("connected", Ag32SoftIpKind.Sync, "regs.0.3", 2, "local");
        OpenIpChecks.Check(package.Layout.TryBind(bank, [wired, bank], out var matched, out var sameBank) &&
            sameBank == bank && matched.Words.SequenceEqual(config.Words) &&
            package.Layout.TryBind(bank, [meter, bank], out var another, out var larger) &&
            larger.Parameter == 7 && another.Words.SequenceEqual([4, 5, 6]), "reuse permissions, protect active slots");
        var custom = bank with
        {
            Parameter = 1,
            Map = new()
            {
                Word0 = new(4),
                StatusOffset = 8
            }
        };
        OpenIpChecks.Check(package.Layout.TryBind(custom, [wired, custom], out var assigned, out var grown) &&
            grown.Parameter == 4 && grown.Map!.Word0.Offset == 4 && grown.Map.StatusOffset == 8 &&
            assigned.Words.All(i => i != 0), "grow without overwriting wired bits and reserved offsets");
        Ag32SoftIpPreview Preview(params Ag32SoftIp[] ips) => Ag32PinPlanService.PreviewSoftIp(snap, [], ips);
        void Reject(params Ag32SoftIp[] ips)
        {
            try
            {
                Preview(ips);
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP")
            {
                return;
            }
            throw new InvalidOperationException("Accepted invalid multi-port design");
        }
        foreach (var invalid in new[]
        {
            config with { Values = [0, 12] }, config with { Values = [12] }, config with { Words = [1, 2, 3] },
            config with { Words = [1, 1, 2] }, config with { Sources = ["regs.0.21", "regs.0.16", "regs.0.31"] },
            config with { Sources = ["regs.1.0", "regs.0.16", "regs.0.31"] },
            config with { Sources = ["regs.0.0", "meter.peak", "regs.0.31"] },
            config with { Targets = ["status.21", "local"] }, config with { Targets = ["status.0", "status.11"] },
            config with { Sources = ["MCU", "zero", "zero"] }, config with { Targets = ["gpio", "local"] }
        })
        {
            Reject(meter with
            {
                Settings = invalid
            }, edge, bank);
        }
        Reject(meter, edge with
        {
            Source = "meter.peak"
        }, bank);
        Reject(meter, edge with
        {
            Source = "meter.peak[12]"
        }, bank);
        Reject(meter with
        {
            Package = package with
            {
                Verilog = package.Verilog.Replace("WIDTH-1:0", "7:0")
            }
        }, edge, bank);
        Reject(meter with
        {
            Package = package with
            {
                Verilog = package.Verilog.Replace("input wire mask_post", "input wire extra")
            }
        }, edge, bank);
        Reject(meter with
        {
            Package = package with
            {
                Verilog = package.Verilog.Replace("BITS = 10", "BITS = 11")
            }
        }, edge, bank);
        var gpio = Preview(meter with
        {
            Settings = config with
            {
                Values = [8, 10],
                Sources = ["MCU", "zero", "MCU"],
                Targets = ["gpio", "local"]
            }
        }, edge with
        {
            Source = "meter.peak[7]"
        }, bank);
        OpenIpChecks.Check(gpio.Links.Sum(l => l.Width) == 17 && gpio.Header.Contains("SX_meter_Drive_a") &&
            gpio.Header.Contains("SX_meter_Sample_peak"), "GPIO buses and bit selection");
        var wide = new Ag32IpLayout(2, "wide", "1.0.0", "总线", [], [new("din", new(32))],
            [new("dout", new(32))], [new("data", new(32), Ag32AhbAccess.RW)]);
        var bus = meter with
        {
            Package = new Ag32IpPackage(new(2, "wide", "1.0.0", "总线", "", 0, 0, 0, null), """
                module sx_open_wide(input wire clk, input wire resetn, input wire [31:0] din, output wire [31:0] dout,
                    input wire [31:0] data_control, input wire data_post, output wire [31:0] data_result);
                    assign dout = din;
                    assign data_result = data_control;
                endmodule
                """) { Layout = wide },
            Settings = new([], ["regs.0.0"], ["status.0"], [3])
        };
        var maximum = Preview(bus, bank);
        OpenIpChecks.Check(maximum.Header.Contains("0xFFFFFFFFu") && maximum.Verilog.Contains("sx_ip_meter_dout[31]") &&
            maximum.Verilog.Contains(".data_control(sx_ip_regs_words[96+:32])") && !maximum.Verilog.Contains("0'b0, "),
            "32-bit status, input and full-word result");
        OpenIpChecks.Check(true, "parameter, width, hidden input cycles, signature, slot and status conflicts rejected");
        if (chain)
        {
            // 与另一种包连线，命名总线直接穿过一个无寄存器的模块。
            var layout = new Ag32IpLayout(2, "pipe", "1.0.0", "透传", [], [new("din", new(12))],
                [new("dout", new(12))], []);
            var pipe = new Ag32SoftIp("pipe", Ag32SoftIpKind.Open, "ports", 0, "local")
            {
                Package = new Ag32IpPackage(new(2, "pipe", "1.0.0", "透传", "", 0, 0, 0, null), """
                    module sx_open_pipe(input wire clk, input wire resetn, input wire [11:0] din, output reg [11:0] dout);
                        always @(posedge clk) dout <= resetn ? din : 0;
                    endmodule
                    """) { Layout = layout },
                Settings = new([], ["meter.peak"], ["status.0"], [])
            };
            meter = meter with
            {
                Settings = config with
                {
                    Targets = ["local", "local"]
                }
            };
            Reject(meter with
            {
                Settings = meter.Settings with
                {
                    Values = [11, 12]
                }
            }, pipe, edge, bank);
            Reject(meter with
            {
                Settings = meter.Settings with
                {
                    Sources = ["zero", "pipe.dout", "zero"]
                }
            }, pipe, edge, bank);
            sample = [meter, pipe, edge, bank];
        }
        var preview = Preview(sample);
        OpenIpChecks.Check(preview.Links.Length == 0 && preview.Verilog.Contains(".WIDTH(12)") &&
            preview.Header.Contains("SX_meter_WORD_mask 3u") && !preview.Header.Contains("SX_meter_Write_hits") &&
            !preview.Header.Contains("SX_meter_Read_limit"), "parameter overrides and narrow directional drivers");
        if (!chain)
        {
            var io = meter with
            {
                Settings = config with
                {
                    Values = [8, 10],
                    Sources = ["MCU", "zero", "MCU"],
                    Targets = ["gpio", "local"]
                }
            };
            foreach (var width in new[] { 8, 4 })
            {
                io = io with
                {
                    Settings = io.Settings! with
                    {
                        Values = [width, 10]
                    }
                };
                await planner.ApplyInterconnectAsync(root, snap, snap.Interconnect!.Links, ips: [io, edge, bank]);
                snap = await planner.ReadAsync(root);
                OpenIpChecks.Check(snap.CanEdit && snap.Interconnect!.Links.Sum(l => l.Width) == 2 * width + 1,
                    "persist and resize GPIO " + width);
            }
        }
        await planner.ApplyInterconnectAsync(root, snap, snap.Interconnect!.Links, ips: sample);
        var saved = await planner.ReadAsync(root);
        OpenIpChecks.Check(saved.CanEdit && saved.Interconnect!.Ips.SequenceEqual(sample) && !saved.Interconnect.NeedsIpRefresh,
            "v2 project roundtrip");
        var main = Path.Combine(root, "src/main.c");
        var source = (await File.ReadAllTextAsync(main)).ReplaceLineEndings("\n");
        var firmware = source.Replace("int main(void)", """
            #include <stddef.h>
            _Static_assert(SX_meter_WIDTH_hits == 12u, "hits width");
            _Static_assert(SX_meter_PARAM_WIDTH == 12u, "sample width");
            _Static_assert(offsetof(SX_regs_Registers, word3) == SX_meter_OFFSET_mask, "mask");
            _Static_assert(offsetof(SX_regs_Registers, word1) == SX_meter_OFFSET_limit, "limit");
            _Static_assert(offsetof(SX_regs_Registers, word2) == SX_meter_OFFSET_hits, "hits");
            volatile uint32_t peak, hits;
            void SX_regs_ISR(void)
            {
                if (SX_regs_IrqSources() & SX_event1_MASK) SX_event1_Clear();
            }

            int main(void)
            """).Replace("    while (1)\n    {\n    }", """
                uint32_t value;
                if (SX_meter_Write_limit(0x1000u)) return 1;
                if (!SX_meter_Write_limit(0x900u) || !SX_meter_Write_mask(0xaffu)) return 2;
                if (!SX_meter_Read_mask(&value) || value != 0xaffu) return 3;
                SX_event1_Clear();
                SX_regs_EnableIrq();
                INT_EnableIntGlobal();
                if (!SX_regs_Write(0u, 0x8fff0055u)) return 4;
                while (1)
                {
                    if (SX_meter_Read_hits(&value)) hits = value;
                    peak = SX_regs_Status() & 0xfffu;
                }
            """);
        OpenIpChecks.Check(firmware.Contains("SX_meter_Read_hits(&value)"), "multi-register C fixture installed");
        await File.WriteAllTextAsync(main, firmware);
    }
}
