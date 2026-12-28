using StudioX.Engine;
using StudioX.Foundation;
using static StudioX.Engine.Ag32SoftIpKind;

internal static class LibraryIpChecks
{
    internal static async Task RunAsync(string tools, string root, string[] names)
    {
        await RouteSelectionChecks.RunAsync();
        var catalog = new ToolsetCatalog(Path.GetFullPath(tools));
        var bank = new Ag32SoftIp("regs", Registers, "AHB", 2, "local");
        var uart = new Ag32SoftIp("line", Uart485, "PAD", 1736, "pads") { LeadTicks = 40, TailTicks = 40 };
        var spi = new Ag32SoftIp("bus", Spi, "PAD", 9, "pads") { LeadTicks = 16, TailTicks = 10, ActiveTicks = 8, IdleTicks = 12 };
        var power = new Ag32SoftIp("sensor", OneWire, "PAD", 200, "pads") { Mode = 14 };
        Ag32SoftIp[] native =
        [
            new("sync", Sync, "PAD", 2, "local"), new("sync", Sync, "PAD", 3, "local"),
            new("key", Debounce, "MCU", 1, "gpio"), new("key", Debounce, "MCU", 1000000, "gpio"),
            new("key", Debounce, "MCU", 16777216, "gpio"),
            new("hit", Edge, "MCU", 1, "gpio"), new("hit", Edge, "MCU", 2, "gpio"), new("hit", Edge, "MCU", 3, "gpio"),
            bank with { Parameter = 1 }, bank, bank with { Parameter = 16 }, bank with { Parameter = 16, LogicOnly = true },
            bank with { Map = new() { Word0 = new(0x200, Ag32AhbAccess.RO), Word1 = new(0xffc, Ag32AhbAccess.WO) } },
            new("axis", Encoder, "PAD", 2, "position"),
            new("axis", Encoder, "PAD", 8, "position") { Channels = 4, Divider = 16 },
            new("axis", Encoder, "PAD", 256, "position") { Channels = 4, Divider = 4096 },
            new("drive", Pwm, "off", 8, "local"),
            new("drive", Pwm, "off", 5000, "pads") { Center = true, DeadTicks = 20 },
            new("drive", Pwm, "off", 65535, "pads") { Center = true, DeadTicks = 255 },
            uart with { Parameter = 16, Mode = 1, LeadTicks = 1, TailTicks = 3, Inverted = true }, uart,
            uart with { Parameter = 65535, Mode = 3, LeadTicks = 4095, TailTicks = 4095 },
            spi with { Parameter = 1, LeadTicks = 4, TailTicks = 3, ActiveTicks = 4, IdleTicks = 4 }, spi,
            spi with { Parameter = 24, Mode = 3, LsbFirst = true, Inverted = true, LeadTicks = 4095, TailTicks = 4095, ActiveTicks = 4095, IdleTicks = 4095 },
            power with { Parameter = 8, Mode = 12 }, power, power with { StrongPullup = true, Parameter = 255 }
        ];
        var snap = await new Ag32PinPlanService(catalog).ReadAsync(root);
        // 预算用例组合的是临时电路，不能要求用户先解除实际工程的封装脚绑定。
        if (snap.Interconnect == null)
        {
            throw new InvalidDataException(string.Join("\n", snap.Diagnostics));
        }
        snap = snap with
        {
            Assignments = []
        };
        Ag32SoftIpPreview Preview(params Ag32SoftIp[] items) => Ag32PinPlanService.PreviewSoftIp(snap, [], items);
        var channel = new Ag32SoftIp("drive", Pwm, "off", 5000, "local") { Center = true, DeadTicks = 20 };
        var second = channel with
        {
            Name = "drive2",
            Word = 1
        };
        var shared = Preview(bank, channel, second);
        var separate = Preview(bank, channel, second with
        {
            Center = false
        });
        OpenIpChecks.Check(shared.Estimate.Lut < separate.Estimate.Lut &&
            shared.Estimate.Lut == shared.InstanceEstimates.Values.Sum(item => item.Lut), "shared PWM timebase counted once");
        var full = bank with
        {
            Parameter = 16
        };
        OpenIpChecks.Check(Preview(full).Estimate.M9k == 1 && Preview(full with
        {
            LogicOnly = true
        }).Estimate.M9k == 0,
            "BRAM fallback changes estimate");
        Ag32IpEstimate SerialBank(int bits) => Preview([full, .. Enumerable.Range(0, 16).Select(i =>
            spi with { Name = $"bus{i}", Parameter = bits, Word = i, Target = "local" })]).Estimate;
        OpenIpChecks.Check(!SerialBank(9).Over && SerialBank(24).Over, "LUT overflow before synthesis");
        var directories = Directory.GetDirectories("examples/ag32-soft-ip").Order().ToArray();
        foreach (var kind in Enum.GetValues<Ag32SoftIpKind>().Where(k => k != Open))
        {
            var nativePackage = Ag32BuiltInIp.For(kind);
            var id = nativePackage.Descriptor.Id;
            var source = directories.Single(d => Path.GetFileName(d) == id);
            if (!ReferenceEquals(nativePackage, await Ag32IpPackage.ImportAsync(Path.Combine(source, "ip.json"))))

            {
                throw new InvalidDataException(id);
            }
        }
        using (var temp = new ToolWorkspace())
        {
            var source = Path.Combine("examples", "ag32-soft-ip", "onewire");
            foreach (var file in new[] { "ip.json", "tb.v", "core.v", "driver.h.in" })

            {
                File.Copy(Path.Combine(source, file), Path.Combine(temp.DirectoryPath, file));
            }
            await File.AppendAllTextAsync(Path.Combine(temp.DirectoryPath, "driver.h.in"), "\n/* external override */");
            try
            {
                await Ag32IpPackage.ImportAsync(Path.Combine(temp.DirectoryPath, "ip.json"));
                throw new InvalidDataException("modified native driver accepted");
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP" && ex.Message.Contains("不一致"))
            {
            }
        }
        OpenIpChecks.Check(true, "all dedicated imports, altered driver rejected");
        var failed = 0;
        var count = 0;
        async Task Exercise(Ag32SoftIp ip, Ag32SoftIp[]? design = null)
        {
            var id = ip.Definition.Descriptor.Id;
            var label = $"{id} {ip.Parameter} {ip.Mode} {ip.Settings?.Values.FirstOrDefault()}";
            try
            {
                var wave = await Ag32IpSelfTest.RunAsync(catalog, root, ip, design: design);
                Console.WriteLine($"PASS {label} signals={wave.Signals.Length} end={wave.EndTick}");
                count++;
            }
            catch (StudioXException ex)
            {
                failed++;
                Console.WriteLine($"FAIL {label} {ex.Message}");
            }
        }
        foreach (var directory in directories)
        {
            var id = Path.GetFileName(directory);
            if (names.Length > 0 && !names.Contains(id))
            {
                continue;
            }
            var package = await Ag32IpPackage.ImportAsync(Path.Combine(directory, "ip.json"));
            if (package.Layout is not { FormatVersion: 3, Resources: not null } layout)
            {
                throw new InvalidDataException(id);
            }
            if (layout.Binding != null)
            {
                var instances = native.Where(p => p.Kind.ToString() == layout.Binding).ToArray();
                if (instances.Length == 0 || instances[0].Definition != package)
                {
                    throw new InvalidDataException(id);
                }
                foreach (var ip in instances)
                {
                    await Exercise(ip);
                }
                if (id == "registers")
                {
                    var wide = Ag32IpAuthoring.RegisterBank("wide", "控制和采样", "1.0.0", 32, 4, 4, 8);
                    OpenIpChecks.Check(wide.Layout!.TryBind(bank, [bank], out var config, out var mapped), "mixed mailbox map");
                    var owner = new Ag32SoftIp("port1", Open, "ports", 0, "local") { Package = wide, Settings = config };
                    await Exercise(mapped, [mapped, owner]);
                    var named = Ag32PinPlanService.HandshakeExample();
                    await Exercise(named[^1], named);
                    var mix = new[] { bank with { Parameter = 16 }, uart, new Ag32SoftIp("pwm", Pwm, "off", 10, "local") { Word = 1 } };
                    await Exercise(mix[0], mix);
                    // 连续窗口的首末地址低四位相同。交换物理位置后，首字放 M9K，
                    // 末字放 STATUS，原 STATUS 地址放 UART，不能按逻辑字号猜测归属。
                    var moved = mix[0] with
                    {
                        Map = new Ag32AhbMap { Word0 = new(16), StatusOffset = 64 }.WithWord(15, new(0))
                    };
                    await Exercise(moved, [moved, mix[1], mix[2]]);
                    // 地址连续但包含 RO、WO 时仍须逐字判定权限，不能只判断范围。
                    var limited = mix[0] with
                    {
                        Map = new()
                        {
                            Word2 = new(8, Ag32AhbAccess.RO),
                            Word3 = new(12, Ag32AhbAccess.WO)
                        }
                    };
                    await Exercise(limited, [limited, mix[1], mix[2]]);
                    foreach (var n in new[] { 9, 10 })
                    {
                        mix[0] = bank with
                        {
                            Parameter = n
                        };
                        OpenIpChecks.Check(Preview(mix).Estimate.M9k == (n == 10 ? 1 : 0), $"M9K threshold with {n - 2} free words");
                        await Exercise(mix[0], mix);
                    }
                    // 0 与十个独热偏移无法压缩到八根地址线。最后一个通用字单独成组。
                    var sparse = new Ag32AhbMap { StatusOffset = 0xffc };
                    for (var i = 1; i <= 10; i++)
                    {
                        sparse = sparse.WithWord(i, new(1 << (i + 1)));
                    }
                    var scattered = bank with
                    {
                        Parameter = 12,
                        Map = sparse
                    };
                    await Exercise(scattered, [scattered, uart with { Word = 11 }]);
                }
                continue;
            }
            if (!layout.TryBind(bank, [bank], out var cfg, out _))
            {
                throw new InvalidDataException(id);
            }
            var covered = new HashSet<Ag32IpSettings>();
            foreach (var choice in new[] { 0, 1, 2 })
            {
                var values = layout.Parameters.Select(p => choice == 0 ? p.Minimum : choice == 2 ? p.Maximum :
                    p.DefaultValue == p.Maximum ? (p.Maximum + p.Minimum) / 2 : p.DefaultValue);
                var ip = new Ag32SoftIp("probe", Open, "ports", 0, "local")
                {
                    Package = package,
                    Settings = cfg with { Values = [.. values] }
                };
                if (covered.Add(ip.Settings))
                {
                    await Exercise(ip);
                }
            }
        }
        Console.WriteLine($"PASS={count} FAIL={failed}");
        if (failed != 0 || count == 0)
        {
            throw new InvalidDataException("library checks");
        }
    }
}
