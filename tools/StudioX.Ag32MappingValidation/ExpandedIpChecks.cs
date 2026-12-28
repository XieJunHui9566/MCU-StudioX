using StudioX.Engine;
using StudioX.Foundation;
using static StudioX.Engine.Ag32SoftIpKind;

internal static class ExpandedIpChecks
{
    internal static async Task ConfigureAsync(Ag32PinPlanService planner, Ag32PinPlanSnapshot snap, string root, string mode)
    {
        var bank = new Ag32SoftIp("regs", Registers, "AHB", 16, "local");
        Ag32SoftIp[] ips = mode is "SHARED" or "MIXED" or "HYBRID" ? LegacyExamples.SharedBankExample() : [bank];
        if (mode == "CATALOG")
        {
            ips = Ag32PinPlanService.SharedBankExample();
            var counter = Ag32PinPlanService.CounterExample()[0];
            var layout = counter.Definition.Layout!;
            for (var i = 0; i < 8; i++)
            {
                OpenIpChecks.Check(layout.TryBind(ips[^1], ips, out var config, out var next) &&
                    config.Words.Single() == i + 8, $"bind format 3 counter {i}");
                var item = counter with
                {
                    Name = $"count{i}",
                    Settings = config with
                    {
                        Sources = [$"regs.0.{i}"]
                    }
                };
                ips = Ag32IpLayout.MoveWindow([.. ips[..^1], item, next], ips.Length - 1, 0x24 + 4 * i);
            }
            OpenIpChecks.Check(ips.All(ip => ip.Definition.Descriptor.FormatVersion == 3) &&
                !layout.TryBind(ips[^1], ips, out _, out _), "full format 3 bank");
        }
        if (mode == "HYBRID_V3")
        {
            ips = Ag32PinPlanService.SharedBankExample();
        }
        if (mode is "HYBRID" or "HYBRID_V3")

        {
            ips[^1] = ips[^1] with
            {
                Parameter = 16,
                Map = ips[^1].Map!.WithWord(15, new(0x824))
            };
        }
        if (mode == "LOGIC_ONLY")
        {
            ips = [bank with { LogicOnly = true }];
        }
        if (mode == "MIXED")
        {
            var modules = ips[..^1].ToList();
            bank = ips[^1];
            var counter = LegacyExamples.CounterExample()[0];
            for (var i = 0; i < 8; i++)
            {
                OpenIpChecks.Check(Ag32AhbMap.TryAllocate(bank, modules, [Ag32AhbAccess.RW], false, out var slots,
                    out var next) && slots[0] == i + 8, $"bind counter {i}");
                bank = next;
                modules.Add(counter with
                {
                    Name = $"count{i}",
                    Parameter = 8,
                    Word = slots[0],
                    Source = $"regs.0.{i}"
                });
            }
            OpenIpChecks.Check(!Ag32AhbMap.TryAllocate(bank, modules, [Ag32AhbAccess.RW], false, out _, out var same)
                && same == bank, "no free slot in mixed bank");
            ips = [.. modules, bank];
        }
        if (mode == "FRAME")
        {
            var package = await Ag32IpPackage.ImportAsync(Path.Combine("examples", "ag32-soft-ip", "atomic_outputs", "ip.json"));
            OpenIpChecks.Check(package.Layout!.TryBind(bank with
            {
                Parameter = 1
            }, [], out var config, out var next) &&
                config.WindowOffset == 64 && next.Parameter == 16, "format 3 atomic frame");
            ips = [new("frame", Open, "ports", 0, "local") { Package = package, Settings = config }, next];
        }
        if (mode == "SPARSE")
        {
            var package = await Ag32IpPackage.ImportAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "atomic_outputs", "ip.json"));
            var layout = package.Layout!;
            var start = bank with
            {
                Parameter = 1
            };
            OpenIpChecks.Check(layout.TryBind(start, [start], out var config, out var grown) &&
                grown.Parameter == 16 && config.Words.SequenceEqual(Enumerable.Range(0, 16)), "bind 16 named registers");
            var frame = new Ag32SoftIp("frame", Open, "ports", 0, "local") { Package = package, Settings = config };
            var map = grown.Map!.WithWord(7, new(0x800, Ag32AhbAccess.WO)).WithWord(15, new(0xffc, Ag32AhbAccess.RO));
            bank = grown with
            {
                Map = map
            };
            ips = [frame, bank];
            OpenIpChecks.Check(!layout.TryBind(bank, ips, out _, out var unchanged) && unchanged == bank,
                "reject exhausted bank without mutating mapped instances");
            Reject(frame, bank with
            {
                Map = map.WithWord(15, new(0x10, Ag32AhbAccess.RO))
            });
            Reject(frame, bank with
            {
                Map = map.WithWord(15, new(0xffc, Ag32AhbAccess.RW))
            });
            Reject(frame, bank with
            {
                Map = map with
                {
                    Extra = []
                }
            });
            Reject(frame, bank with
            {
                Parameter = 15
            });
            Reject(frame with
            {
                Settings = config with
                {
                    Words = config.Words.SetItem(15, 16)
                }
            }, bank);
            Reject(frame with
            {
                Package = package with
                {
                    Layout = layout with
                    {
                        Registers = layout.Registers.Add(layout.Registers[0])
                    }
                }
            }, bank);
            var wired = new Ag32SoftIp("wired", Sync, "regs.15.31", 2, "local");
            OpenIpChecks.Check(!layout.TryBind(start, [wired, start], out _, out unchanged) && unchanged == start,
                "protect existing wiring even during expansion");
        }
        if (mode == "FULL_BANK")
        {
            var pwm = new Ag32SoftIp("drive", Pwm, "off", 500, "local") { Word = 15 };
            var axis = new Ag32SoftIp("axis", Ag32SoftIpKind.Encoder, "MCU", 8, "position");
            Reject(pwm, axis, bank);
            Reject(pwm, bank, new("rise", Edge, "MCU", 1, "status.16"));
            Reject(bank with
            {
                Parameter = 17
            });
            var plan = snap.Interconnect!;
            var noBus = snap with
            {
                Interconnect = plan with
                {
                    SystemPorts = plan.SystemPorts.Where(p => p != "bus_clock").ToArray()
                }
            };
            try
            {
                Ag32PinPlanService.PreviewSoftIp(noBus, [], [bank]);
                throw new InvalidOperationException("Accepted M9K without bus_clock");
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP" && ex.Message.Contains("bus_clock"))
            {
            }
            var fallback = Ag32PinPlanService.PreviewSoftIp(noBus, [], [bank with { LogicOnly = true }]);
            OpenIpChecks.Check(!fallback.Verilog.Contains("store_clk") &&
                Ag32PinPlanService.PreviewSoftIp(snap with
                {
                    Clocks = snap.Clocks with
                    {
                        BusMhz = 0
                    }
                }, [], [bank])
                    .Manifest.Contains("M9K 时钟余量"), "missing BUSCLK port, logic fallback and shared clock warning");
            var pwmView = Ag32PinPlanService.PreviewSoftIp(snap, [], [pwm, bank]);
            OpenIpChecks.Check(pwmView.Header.Contains(">> 16") && pwmView.Manifest.Contains("STATUS[16]"),
                "extended PWM status and conflicts");
        }
        void Reject(params Ag32SoftIp[] design)
        {
            try
            {
                Ag32PinPlanService.PreviewSoftIp(snap, [], design);
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP")
            {
                return;
            }
            throw new InvalidOperationException("Accepted invalid extended bank");
        }
        var preview = Ag32PinPlanService.PreviewSoftIp(snap, [], ips);
        if (mode == "CATALOG")

        {
            OpenIpChecks.Check(preview.Estimate is { Unknown: 0, Lut: > 0, M9k: 0 } &&
                            preview.Registers.Contains("right BASE=0x60010200") && preview.Registers.Contains("count7 BASE=0x60010040"),
                            "format 3 addresses and budget");
        }
        var m9k = mode is "FULL_BANK" or "HYBRID" or "HYBRID_V3";
        OpenIpChecks.Check(preview.Verilog.Contains(".store_clk(bus_clock)") == m9k &&
            preview.Verilog.Contains("alta_ram9k") == m9k &&
            preview.Manifest.Contains("1 块 M9K") == m9k, "storage selection");
        OpenIpChecks.Check(preview.Manifest.Contains(mode switch
        {
            "SHARED" or "HYBRID" or "HYBRID_V3" => "right.hits",
            "CATALOG" or "MIXED" => "count7",
            "FRAME" => "frame.live7",
            "SPARSE" => "+0xFFC",
            _ => "+0x40"
        }), "extended manifest");
        await planner.ApplyInterconnectAsync(root, snap, [], ips: ips);
        var saved = await planner.ReadAsync(root);
        OpenIpChecks.Check(saved.CanEdit && saved.Interconnect!.Ips.SequenceEqual(ips) && !saved.Interconnect.NeedsIpRefresh,
            "expanded bank roundtrip");
        var main = Path.Combine(root, "src/main.c");
        var source = (await File.ReadAllTextAsync(main)).ReplaceLineEndings("\n");
        var sample = mode is "FRAME" or "SPARSE" ? """
            _Static_assert(SX_frame_OFFSET_stage7 == 0x800u, "commit");
            _Static_assert(SX_frame_OFFSET_live7 == 0xffcu, "end");
            _Static_assert(offsetof(SX_regs_Registers, word15) == SX_frame_OFFSET_live7, "sparse");
            volatile uint32_t live;
            int main(void)
            {
                uint32_t value;
                SX_frame_Write_stage0(0xA5u);
                SX_frame_Write_stage7(0x5Au);
                while (1)
                {
                    if (SX_frame_Read_live7(&value)) live = value;
                }
            }
            """ : mode is "CATALOG" or "SHARED" or "MIXED" or "HYBRID" or "HYBRID_V3" ? """
            _Static_assert(offsetof(SX_regs_Registers, word7) == SX_right_OFFSET_hits, "right");
            _Static_assert(offsetof(SX_regs_Registers, word3) == SX_left_OFFSET_hits, "left");
            volatile uint32_t left_hits, right_hits;
            void SX_regs_ISR(void)
            {
                uint32_t pending = SX_regs_IrqSources();
                if (pending & SX_event1_MASK) SX_event1_Clear();
                if (pending & SX_event2_MASK) SX_event2_Clear();
            }
            int main(void)
            {
                uint32_t value;
                SX_left_Write_limit(32);
                SX_right_Write_limit(48);
                SX_left_Write_mask(255);
                SX_right_Write_mask(119);
            #ifdef CHECK_COUNTERS
                SX_count7_WriteWord(0x50u);
            #endif
                SX_regs_EnableIrq();
                INT_EnableIntGlobal();
                SX_regs_Write(0, 0x80001234u);
                SX_regs_Write(4, 0x8000f456u);
                while (1)
                {
            #ifdef CHECK_COUNTERS
                    SX_count7_ReadWord(&value);
            #endif
                    if (SX_left_Read_hits(&value)) left_hits = value;
                    if (SX_right_Read_hits(&value)) right_hits = value;
                }
            }
            """ : """
            _Static_assert(offsetof(SX_regs_Registers, words[3]) == 12, "legacy");
            _Static_assert(offsetof(SX_regs_Registers, word4) == 20, "extension");
            _Static_assert(offsetof(SX_regs_Registers, word15) == 64, "end");
            volatile uint32_t errors;
            int main(void)
            {
                uint32_t value;
                for (uint32_t i = 0; i < SX_regs_WORDS; i++) SX_regs_Write(i, 0xA55Au + i);
                while (1)
                {
                    for (uint32_t i = 0; i < SX_regs_WORDS; i++)
                        if (!SX_regs_Read(i, &value) || value != 0xA55Au + i) errors++;
                }
            }
            """;
        if (mode == "FRAME")

        {
            sample = sample.Replace("0x800u", "0x5cu").Replace("0xffcu", "0x7cu").Replace("SX_frame_Write_stage7", "SX_frame_Commit");
        }
        if (mode is "MIXED" or "CATALOG")
        {
            sample = "#define CHECK_COUNTERS\n" + sample;
        }
        await File.WriteAllTextAsync(main, source[..source.IndexOf("int main(void)", StringComparison.Ordinal)] +
            "#include <stddef.h>\n_Static_assert(offsetof(SX_regs_Registers, events) == 16, \"status\");\n" + sample + "\n");
    }
}
