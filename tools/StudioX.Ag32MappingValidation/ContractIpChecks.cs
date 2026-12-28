using StudioX.Engine;
using StudioX.Foundation;

internal static class ContractIpChecks
{
    internal static async Task ConfigureAsync(ToolsetCatalog catalog, Ag32PinPlanService planner, Ag32PinPlanSnapshot snap, string root)
    {
        var bank = new Ag32SoftIp("regs", Ag32SoftIpKind.Registers, "AHB", 1, "local");
        List<Ag32SoftIp> modules = [];
        foreach (var (id, name) in new[] { ("register_port", "io1"), ("edge_meter", "meter1"), ("pulse_train", "burst1") })
        {
            var package = await Ag32IpPackage.ImportAsync(Path.Combine("examples/ag32-soft-ip", id, "ip.json"));
            var layout = package.Layout!;
            OpenIpChecks.Check(layout.TryBind(bank, [.. modules, bank], out var config, out var mapped), id + " bind");
            bank = mapped;
            if (name == "io1")
            {
                config = config with
                {
                    Sources = ["zero"]
                };
            }
            if (name == "meter1")
            {
                config = config with
                {
                    Sources = ["burst1.pulse"]
                };
            }
            var module = new Ag32SoftIp(name, Ag32SoftIpKind.Open, "ports", 0, "local") { Package = package, Settings = config };
            var p = layout.Parameters[0];
            foreach (var width in new[] { p.Minimum, p.DefaultValue, p.Maximum }.Distinct())
            {
                var wave = await Ag32IpSelfTest.RunAsync(catalog, root, module with
                {
                    Settings = config with
                    {
                        Values = [width]
                    }
                });
                OpenIpChecks.Check(wave.Signals.Length != 0, id + " self test width " + width);
            }
            modules.Add(module);
        }
        bank = bank with
        {
            Map = bank.Map! with
            {
                Interrupt = 2,
                InterruptMask = 0x40000000
            }
        };
        Ag32SoftIp[] all = [.. modules, bank];
        OpenIpChecks.Check(modules.Select(m => m.Settings!.WindowOffset).SequenceEqual(new int?[] { 256, 512, 768 }), "stable windows");
        foreach (var invalid in new[] { -256, 0, 256, 257, 512, 4096 })
        {
            try
            {
                Ag32IpLayout.MoveWindow(all, 2, invalid);
                throw new InvalidOperationException("window accepted " + invalid);
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP")
            {
            }
        }
        all = Ag32IpLayout.MoveWindow(all, 2, 0x500);
        void Reject(Ag32IpPackage bad)
        {
            var test = all.ToArray();
            test[2] = test[2] with
            {
                Package = bad
            };
            try
            {
                Ag32PinPlanService.PreviewSoftIp(snap, [], test);
                throw new InvalidOperationException("bad package accepted");
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP")
            {
            }
        }
        var pulse = all[2].Package!;
        var spec = pulse.Layout!;
        void BadRegister(Ag32IpRegister reg) => Reject(pulse with
        {
            Layout = spec with
            {
                Registers = spec.Registers.SetItem(1, reg)
            }
        });
        BadRegister(spec.Registers[1] with
        {
            Offset = 0
        });
        BadRegister(spec.Registers[1] with
        {
            Reset = 4
        });
        BadRegister(spec.Registers[1] with
        {
            Fields = [new("a", 0, 2), new("b", 1, 1)]
        });
        Reject(pulse with
        {
            Bench = pulse.Bench!.Replace("$finish", "$system")
        });
        Reject(pulse with
        {
            Driver = pulse.Driver!.Replace("write:length", "write:state")
        });
        Reject(pulse with
        {
            Driver = pulse.Driver!.Replace("(0u)", "(2u)")
        });
        Reject(pulse with
        {
            Driver = pulse.Driver!.Replace("_Start(", "_Registers(")
        });
        Reject(pulse with
        {
            Layout = spec with
            {
                Resources = spec.Resources! with
                {
                    Parameter = "UNKNOWN"
                }
            }
        });
        OpenIpChecks.Check(true, "invalid fields, resets, offsets, estimates, driver and testbench rejected");
        var preview = Ag32PinPlanService.PreviewSoftIp(snap, [], all);
        OpenIpChecks.Check(preview.Header.Contains("SX_burst1_BASE 0x60010500u") && preview.Header.Contains("SX_io1_RESET_value 0x00000001u") &&
            preview.Verilog.Contains(".BASE(32'h60010000)"),
            "mapped drivers");
        await planner.ApplyInterconnectAsync(root, snap, [], ips: all);
        var saved = await planner.ReadAsync(root);
        OpenIpChecks.Check(saved.Interconnect!.Ips.SequenceEqual(all) && !saved.Interconnect.NeedsIpRefresh, "package snapshot");
        var live = await Ag32IpSummary.ReadAppliedAsync(root);
        OpenIpChecks.Check(live == preview.Registers && live.Contains("burst1 BASE=0x60010500") &&
            live.Contains("complete[1:1]=0x2") && live.Contains("SX_burst1_Read_state(&value)") &&
            !live.Contains("STUDIOX_IP_PASS") && preview.Estimate.Unknown == 0 && preview.Estimate.M9k == 0,
            "same register facts in agent and editor");
        var path = Path.Combine(root, "src/main.c");
        var source = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, source[..source.IndexOf("int main(void)", StringComparison.Ordinal)] + """
            #include <stddef.h>
            _Static_assert(offsetof(SX_io1_Registers, sense) == 8, "gap");
            _Static_assert(SX_burst1_BASE + SX_burst1_REL_state == SX_regs_BASE + SX_burst1_OFFSET_state, "window");
            _Static_assert(SX_burst1_MASK_state_complete == 2u, "field");
            int main(void)
            {
                uint32_t count;
                SX_io1_Enable();
                SX_meter1_Clear();
                SX_burst1_Start(3u);
                while (1) { SX_meter1_Count(&count); }
            }
            """ + "\n");
    }
}
