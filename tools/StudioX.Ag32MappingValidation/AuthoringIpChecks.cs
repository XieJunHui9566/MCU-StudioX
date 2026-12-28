using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

internal static class AuthoringIpChecks
{
    // 两个不同窗口互连，不能靠常量输入、悬空输出或回环优化掉 32 位数据通路。
    internal static async Task FullAsync(ToolsetCatalog catalog, Ag32PinPlanService planner, Ag32PinPlanSnapshot snap, string root)
    {
        var outputs = Ag32IpAuthoring.RegisterBank("controls", "控制", "1.0.0", 32, 4, 4, 0);
        var inputs = Ag32IpAuthoring.RegisterBank("samples", "采样", "1.0.0", 32, 0, 0, 8);
        var bank = new Ag32SoftIp("regs", Ag32SoftIpKind.Registers, "AHB", 1, "local");
        OpenIpChecks.Check(outputs.Layout!.TryBind(bank, [bank], out var first, out var half), "eight controls");
        var writer = new Ag32SoftIp("send", Ag32SoftIpKind.Open, "ports", 0, "local") { Package = outputs, Settings = first };
        OpenIpChecks.Check(inputs.Layout!.TryBind(half, [half, writer], out var second, out var full), "eight inputs");
        var reader = writer with
        {
            Name = "get",
            Package = inputs,
            Settings = second with
            {
                Sources = [.. Enumerable.Range(0, 8).Select(i => $"send.out{i}")]
            }
        };
        Ag32SoftIp[] ips = [full, writer, reader];
        Console.WriteLine($"ESTIMATE {Ag32PinPlanService.PreviewSoftIp(snap, [], ips).Estimate}");
        await planner.ApplyInterconnectAsync(root, snap, [], ips: ips);
        await File.AppendAllTextAsync(Path.Combine(root, "src/main.c"), """

            int check_full_bank(uint32_t *p) { return SX_send_Set7(*p) && SX_get_GetSample7(p); }
            """);
        await SimulateAsync(catalog, root, "FULL");
    }

    internal static async Task HandshakeAsync(ToolsetCatalog catalog, Ag32PinPlanService planner, Ag32PinPlanSnapshot snap, string root)
    {
        var ips = Ag32PinPlanService.HandshakeExample();
        await planner.ApplyInterconnectAsync(root, snap, [], ips: ips);
        var main = Path.Combine(root, "src/main.c");
        var source = await File.ReadAllTextAsync(main);
        await File.WriteAllTextAsync(main, source[..source.IndexOf("int main(void)", StringComparison.Ordinal)] + """
            int main(void)
            {
                SX_request_Drive(0u);
                SX_rx_Drive_ready(1u);
                while (1)
                {
                    if (SX_rx_Sample_armed()) SX_request_Drive(1u);
                    if (SX_rx_Sample_ack()) SX_request_Drive(0u);
                    if (SX_received_Read()) SX_received_Clear();
                }
            }
            """);
        await SimulateAsync(catalog, root, "HANDSHAKE");
    }

    internal static async Task RunAsync(ToolsetCatalog catalog, Ag32PinPlanService planner, Ag32PinPlanSnapshot snap,
        string root, string output)
    {
        static async Task Reject(Func<Task> test)
        {
            try
            {
                await test();
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP")
            {
                return;
            }
            throw new InvalidOperationException("Unexpected acceptance");
        }
        var library = new Ag32IpVersions(output);
        var templates = Ag32IpAuthoring.Templates();
        foreach (var item in templates)
        {
            var clone = Ag32IpAuthoring.Create(item.Id, "demo_" + item.Id, "我的模板", "1.0.0",
                [.. item.Parameters.Select(p => p.Minimum)]);
            var file = await Ag32IpVersions.ExportAsync(clone, output);
            OpenIpChecks.Check(await Ag32IpPackage.ImportAsync(Path.GetDirectoryName(file)!) == clone, "export " + item.Id);
        }
        const string id = "test_io";
        var old = Ag32IpAuthoring.RegisterBank(id, "测控端口", "1.2.0", 4, 1, 1, 2);
        var newer = Ag32IpAuthoring.RegisterBank(id, "测控端口", "1.10.0", 6, 1, 1, 2);
        var layout = newer.Layout!;
        newer = newer with
        {
            Layout = layout with
            {
                Registers = [.. layout.Registers.Reverse()],
                Inputs = [.. layout.Inputs.Reverse()],
                Outputs = [.. layout.Outputs.Reverse()]
            }
        };
        var conflict = Ag32IpAuthoring.RegisterBank(id, "测控端口", "1.2.0", 3, 1, 1, 2);
        var changed = Ag32IpAuthoring.RegisterBank(id, "测控端口", "2.0.0", 4, 2, 0, 2);
        await library.StoreAsync(old);
        await library.StoreAsync(old);
        await library.StoreAsync(newer);
        await Reject(() => library.StoreAsync(conflict));
        await Ag32IpVersions.ExportAsync(old, output);
        await Reject(() => Ag32IpVersions.ExportAsync(old, output));
        OpenIpChecks.Check(library.List().SequenceEqual([(id, "1.10.0"), (id, "1.2.0")]) &&
            await library.ReadAsync(id, "1.2.0") == old, "immutable library and numeric sorting");
        var bank = new Ag32SoftIp("regs", Ag32SoftIpKind.Registers, "AHB", 1, "local");
        OpenIpChecks.Check(old.Layout!.TryBind(bank, [bank], out var settings, out var mapped), "allocate shared bank");
        var io = new Ag32SoftIp("io", Ag32SoftIpKind.Open, "ports", 0, "local")
        {
            Package = old,
            Settings = settings with { Targets = ["gpio", "gpio"], Sources = ["MCU", "zero"] }
        };
        var design = Ag32IpLayout.MoveWindow([mapped, io], 1, 0x300);
        OpenIpChecks.Check(old.Layout.TryBind(design[0], design, out var second, out var both), "second instance");
        Ag32SoftIp[] pair = [both, design[1], io with { Name = "extra", Settings = second }];
        var upgraded = Ag32IpVersions.Switch(pair, await library.ReadAsync(id, "1.10.0"));
        OpenIpChecks.Check(await Ag32IpSelfTest.CheckPackageAsync(catalog, root, newer, design: upgraded) == 4,
            "check default 6, bounds 1/32 and both existing instances at width 4 once");
        OpenIpChecks.Check(upgraded[1].Settings is { Locked: true, WindowOffset: 0x300 } cfg && cfg.Values[0] == 4 &&
            cfg.Sources[1] == "MCU" && cfg.Words[0] == settings.Words[3] && upgraded[2].Package == newer &&
            Ag32IpVersions.Switch(upgraded, old).SequenceEqual(pair), "all instances, locked address and rollback");
        await Reject(() => Task.FromResult(Ag32IpVersions.Switch(pair, conflict)));
        await Reject(() => Task.FromResult(Ag32IpVersions.Switch(pair, changed)));
        foreach (var replacement in new[]
        {
            layout.Registers[0] with { Reset = 1 },
            layout.Registers[0] with { Offset = 64 },
            layout.Registers[0] with { Fields = [new("flag", 0, 1)] }
        })
        {
            var altered = newer with
            {
                Layout = layout with
                {
                    Registers = layout.Registers.SetItem(0, replacement)
                }
            };
            await Reject(() => Task.FromResult(Ag32IpVersions.Switch(pair, altered)));
        }
        var narrow = newer with
        {
            Layout = layout with
            {
                Parameters = [layout.Parameters[0] with { Minimum = 5 }]
            }
        };
        await Reject(() => Task.FromResult(Ag32IpVersions.Switch(pair, narrow)));
        var multi = Ag32PinPlanService.PeakExample();
        multi[0] = multi[0] with
        {
            Settings = multi[0].Settings! with
            {
                Values = [12, 10]
            }
        };
        var peak = multi[0].Package!;
        var reversed = peak with
        {
            Descriptor = peak.Descriptor with
            {
                Version = "3.0.0"
            },
            Layout = peak.Layout! with
            {
                Version = "3.0.0",
                Parameters = [.. peak.Layout.Parameters.Reverse()]
            }
        };
        var migrated = Ag32IpVersions.Switch(multi, reversed);
        OpenIpChecks.Check(migrated[0].Settings!.Values.SequenceEqual(multi[0].Settings!.Values.Reverse()) &&
            Ag32IpVersions.Switch(migrated, peak).SequenceEqual(multi), "reordered parameters and rollback");
        await File.AppendAllTextAsync(Path.Combine(output, "soft-ip", "versions", id, "1.10.0", "core.v"), "\n// modified");
        await Reject(() => library.ReadAsync(id, "1.10.0"));
        var full = Ag32IpAuthoring.RegisterBank("full_io", "满配", "1.0.0", 8, 4, 4, 8);
        OpenIpChecks.Check(await Ag32IpSelfTest.CheckPackageAsync(catalog, root, full) == 3, "16-word template at 1/8/32 bits");
        var bridge = Ag32IpAuthoring.Create("event_bridge", "handshake", "握手接收", "1.0.0", []);
        OpenIpChecks.Check(await Ag32IpSelfTest.CheckPackageAsync(catalog, root, bridge) == 1, "synchronous event receiver");
        var receiver = new Ag32SoftIp("rx", Ag32SoftIpKind.Open, "ports", 0, "local")
        {
            Package = bridge,
            Settings = bridge.Layout!.Defaults() with
            {
                Sources = ["sync1.out", "MCU"],
                Targets = ["gpio", "gpio", "gpio"]
            }
        };
        var sync = new Ag32SoftIp("sync1", Ag32SoftIpKind.Sync, "MCU", 3, "local");
        var final = Ag32IpVersions.Switch([.. design, sync, receiver], newer);
        await Reject(() => Task.FromResult(Ag32PinPlanService.PreviewSoftIp(snap, [],
            [receiver with { Settings = receiver.Settings with { Sources = ["PAD", "MCU"] } }])));
        var preview = Ag32PinPlanService.PreviewSoftIp(snap, [], final);
        OpenIpChecks.Check(!preview.Header.Contains("SX_io_Read_ctrl1") && !preview.Header.Contains("SX_io_Write_sample0") &&
            preview.Header.Contains("SX_io_BASE 0x60010300u"), "no illegal C accessors");
        Console.WriteLine($"ESTIMATE {preview.Estimate}");
        await planner.ApplyInterconnectAsync(root, snap, [], ips: final);
        var saved = await planner.ReadAsync(root);
        OpenIpChecks.Check(saved.CanEdit && saved.Interconnect!.Ips.SequenceEqual(final) && !saved.Interconnect.NeedsIpRefresh,
            "snapshot independent of changed library");
        var main = Path.Combine(root, "src/main.c");
        var source = await File.ReadAllTextAsync(main);
        await File.WriteAllTextAsync(main, source[..source.IndexOf("int main(void)", StringComparison.Ordinal)] + """
            #include <stddef.h>
            _Static_assert(offsetof(SX_io_Registers, sample0) == 8u, "offset");
            _Static_assert(SX_io_WIDTH_out0 == 4u, "retained width");
            int main(void)
            {
                uint32_t value;
                SX_io_Set0(5u);
                SX_io_Set1(8u);
                while (1) { (void)SX_io_GetSample0(&value); }
            }
            """);
        await SimulateAsync(catalog, root, "AUTHOR");
    }

    private static async Task SimulateAsync(ToolsetCatalog catalog, string root, string scenario)
    {
        var bench = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures/author.v"));
        await File.WriteAllTextAsync(Path.Combine(root, "sim/tb_user_logic.v"), $"`define TEST_{scenario}\n" + bench);
        var engine = new HdlSimulationEngine(catalog);
        var options = (await engine.ReadSettingsAsync(root)) with
        {
            TestbenchTop = "tb_author",
            DurationNanoseconds = 4000,
            WaveformSignals = ["req", "ack", "pulse", "armed", "rd", "err"]
        };
        await engine.SaveSettingsAsync(root, options);
        var sim = await engine.RunAsync(root, options);
        OpenIpChecks.Check((await File.ReadAllTextAsync(sim.LogPath)).Contains("AUTHOR_OK"), $"{scenario} AHB RTL");
    }
}
