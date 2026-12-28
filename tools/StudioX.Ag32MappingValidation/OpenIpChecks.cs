using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;
using StudioX.Packages;
using static StudioX.Engine.Ag32SoftIpKind;
using static StudioX.Engine.Ag32AhbAccess;

internal static class OpenIpChecks
{
    internal static async Task RunAsync(string tools, string directory, string archive, string[] options)
    {
        var expand = options.Contains("--expand");
        var signal = options.Contains("--signal");
        var example = options.FirstOrDefault(o => o is "--author" or "--author-full" or "--handshake" or "--interlock" or "--interlock-8");
        var allLayouts = options.Contains("--all-layouts");
        var multi = options.Contains("--multi");
        var scenarios = new Dictionary<string, string>
        {
            ["--frame"] = "FRAME",
            ["--catalog"] = "CATALOG",
            ["--contract"] = "CONTRACT",
            ["--mixed"] = "MIXED",
            ["--full"] = "FULL_BANK",
            ["--sparse"] = "SPARSE",
            ["--hybrid"] = "HYBRID",
            ["--hybrid-v3"] = "HYBRID_V3",
            ["--logic-only"] = "LOGIC_ONLY"
        };
        var selected = options.Where(scenarios.ContainsKey).ToArray();
        if (selected.Length > 1 || options.Contains("--gpio") && options.Contains("--chain") ||
            allLayouts && (example == null || !options.Contains("--build")) ||
            options.Any(o => example != null ? o != example && o is not ("--build" or "--all-layouts") :
                signal ? o is not ("--signal" or "--build") :
                expand ? o is not ("--expand" or "--build") && !scenarios.ContainsKey(o) :
                multi ? o is not ("--multi" or "--chain" or "--gpio" or "--build") :
                o is not ("--no-irq" or "--roles" or "--build")))

        {
            throw new ArgumentException("Use --author, --author-full, --handshake, --interlock or --interlock-8 [--build [--all-layouts]], or --signal, [--no-irq] [--roles], --multi [--chain|--gpio], --expand [--frame|--catalog|--contract|--full|--sparse|--mixed|--hybrid|--hybrid-v3|--logic-only], optional --build");
        }
        var irq = !options.Contains("--no-irq");
        var output = Path.GetFullPath(directory);
        if (Directory.Exists(output))
        {
            throw new IOException("Use a new validation directory.");
        }
        Directory.CreateDirectory(output);
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        var catalog = new ToolsetCatalog(Path.GetFullPath(tools));
        var planner = new Ag32PinPlanService(catalog);
        var root = Path.Combine(output, "开放软IP");
        await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "open_ip", root, enableAg32Logic: true);
        var snap = await planner.ReadAsync(root);
        Check(snap.Clocks.SysMhz == 200, "200 MHz SYSCLK");
        if (example != null)
        {
            if (example is "--interlock" or "--interlock-8")

            {
                await InterlockChecks.ConfigureAsync(catalog, planner, snap, root, example == "--interlock" ? 4 : 8);
            }
            else if (example == "--handshake")
            {
                await AuthoringIpChecks.HandshakeAsync(catalog, planner, snap, root);
            }
            else if (example == "--author-full")
            {
                await AuthoringIpChecks.FullAsync(catalog, planner, snap, root);
            }
            else
            {
                await AuthoringIpChecks.RunAsync(catalog, planner, snap, root, output);
            }
            if (options.Contains("--build"))
            {
                await BuildAsync(catalog, output, root, "AUTHOR", allLayouts);
            }
            return;
        }
        if (signal)
        {
            await SignalIpChecks.RunAsync(catalog, planner, snap, root);
            if (options.Contains("--build"))
            {
                await BuildAsync(catalog, output, root, "SIGNAL");
            }
            return;
        }
        if (expand)
        {
            var mode = selected.Length == 0 ? "SHARED" : scenarios[selected[0]];
            if (mode == "CONTRACT")
            {
                await ContractIpChecks.ConfigureAsync(catalog, planner, snap, root);
            }
            else
            {
                await ExpandedIpChecks.ConfigureAsync(planner, snap, root, mode);
            }
            await VerifyAsync(catalog, output, root, mode is "CATALOG" or "CONTRACT" or "SHARED" or "MIXED" or "HYBRID" or "HYBRID_V3", options.Contains("--build"), false, mode: mode);
            return;
        }
        if (multi)
        {
            var gpio = options.Contains("--gpio");
            if (gpio)
            {
                await MultiIpChecks.ConfigureGpioAsync(planner, snap, root);
            }
            else
            {
                await MultiIpChecks.ConfigureAsync(planner, snap, root, options.Contains("--chain"));
            }
            await VerifyAsync(catalog, output, root, !gpio, options.Contains("--build"), true, gpio);
            return;
        }
        var folder = Path.Combine(output, "counter");
        Directory.CreateDirectory(folder);
        var fixture = Path.Combine(AppContext.BaseDirectory, "fixtures");
        foreach (var file in new[] { "ip.json", "core.v" })

        {
            File.Copy(Path.Combine(fixture, "pulse_counter", file), Path.Combine(folder, file));
        }
        var module = await Ag32IpPackage.ImportAsync(Path.Combine(folder, "ip.json"));
        var json = await File.ReadAllTextAsync(Path.Combine(folder, "ip.json"));
        foreach (var invalid in new[] { json.Replace("{", "{\"access\":null,"), json.Replace("{", "{\"run\":true,"),
                     json.Replace("\"RW\"", "1"), json.Replace("RW", "RW, RO"), json.Replace("pulse_counter", "../counter") })
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "ip.json"), invalid);
            try
            {
                await Ag32IpPackage.ImportAsync(Path.Combine(folder, "ip.json"));
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP")
            {
                continue;
            }
            throw new InvalidOperationException("Accepted invalid manifest.");
        }
        Check(true, "duplicate and unknown fields, numeric access and invalid id rejected");
        File.Delete(Path.Combine(folder, "core.v"));
        File.Delete(Path.Combine(folder, "ip.json"));
        var map = new Ag32AhbMap
        {
            Word0 = new(0x3c0),
            Word1 = new(0x44, WO),
            Word2 = new(0xffc, RO),
            Word3 = new(0x2c),
            StatusOffset = 0x80,
            Interrupt = irq ? 2 : -1,
            InterruptMask = irq ? 0x80000000u : 0
        };
        var bank = new Ag32SoftIp("regs", Registers, "AHB", 4, "local") { Map = map };
        var counter = new Ag32SoftIp("count", Open, "regs.1.0", 12, "local") { Package = module, Word = 3 };
        var edge = new Ag32SoftIp("hit", Edge, "count.out", 1, "status.31");
        Ag32SoftIp[] ips = [counter, edge, bank];
        if (irq)
        {
            Check(LegacyExamples.CounterExample().SequenceEqual(ips), "embedded example matches imported files");
        }
        void Reject(Ag32SoftIp[] test, Ag32PinPlanSnapshot? model = null)
        {
            try
            {
                Ag32PinPlanService.PreviewSoftIp(model ?? snap, [], test);
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP")
            {
                return;
            }
            throw new InvalidOperationException("Accepted invalid IP design");
        }
        foreach (var invalid in new[] { map with { Word0 = new(0x44) }, map with { StatusOffset = 0x3c0 },
                     map with { StatusOffset = 0x1000 }, map with { Word1 = new(3) }, map with { Word3 = new(4, RO) },
                     map with { Interrupt = 1, InterruptMask = 1 }, map with { Interrupt = 4, InterruptMask = 0x80000000u } })

        {
            Reject([counter, edge, bank with { Map = invalid }]);
        }
        Reject([counter with { Source = "regs.2.0" }, edge, bank]);
        Reject([counter with { Parameter = 17 }, edge, bank]);
        Reject([counter with { Package = module with { Verilog = module.Verilog + "\nmodule extra; endmodule" } }, edge, bank]);
        Reject([counter with { Package = module with { Verilog = module.Verilog.Replace("[31:0]", "[1:0]") } }, edge, bank]);
        Reject([counter with { Package = module with { Verilog = module.Verilog.Replace("count = 0", "count = $time") } }, edge, bank]);
        if (irq)
        {
            Reject(ips, snap with
            {
                Interconnect = snap.Interconnect! with
                {
                    ReservedUnits = ["LOCAL_INT2"]
                }
            });
            Reject(ips, snap with
            {
                Interconnect = snap.Interconnect! with
                {
                    SystemPorts = [.. snap.Interconnect!.SystemPorts, "local_int"]
                }
            });
        }
        Check(true, "offset, access, package and IRQ conflicts rejected");
        if (options.Contains("--roles"))
        {
            Ag32IpPackage Make(string id, Ag32AhbAccess? access, string ports, string body) =>
                new(module.Descriptor with
                {
                    Id = id,
                    Access = access
                }, $$"""
                    module sx_open_{{id}} #(parameter VALUE = 8) (
                        input wire clk, input wire resetn, input wire din, output wire dout{{ports}}
                    );
                        {{body}}
                    endmodule
                    """);
            var tap = new Ag32SoftIp("tap", Open, "launch.out", 8, "local")
            {
                Package = Make("tap", null, "", "assign dout = din;")
            };
            var launch = new Ag32SoftIp("launch", Open, "regs.0.0", 8, "local")
            {
                Word = 1,
                Package = Make("launch", WO, ", input wire [31:0] control, input wire post", "assign dout = control[0] && !din;")
            };
            var mirror = new Ag32SoftIp("mirror", Open, "hit.out", 8, "local")
            {
                Word = 2,
                Package = Make("mirror", RO, ", output wire [31:0] result", "assign result = {din, 31'b0}; assign dout = din;")
            };
            var onlySignals = Ag32PinPlanService.PreviewSoftIp(snap, [], [tap with { Source = "MCU", Target = "gpio" }]);
            Check(!onlySignals.Verilog.Contains("mem_ahb") && onlySignals.Header.Contains("SX_tap_Drive"), "no mailbox, no bus");
            ips = [launch, tap, counter with { Source = "tap.out" }, edge, mirror, bank];
            var header = Ag32PinPlanService.PreviewSoftIp(snap, [], ips).Header;
            Check(header.Contains("SX_launch_WriteWord") && !header.Contains("SX_launch_ReadWord") &&
                header.Contains("SX_mirror_ReadWord") && !header.Contains("SX_mirror_WriteWord"), "directional wrappers");
        }
        var preview = Ag32PinPlanService.PreviewSoftIp(snap, [], ips);
        Check(preview.Verilog.Contains("output wire [3:0] local_int") == irq &&
            preview.Header.Contains("SX_regs_IRQn") == irq && preview.Header.Contains("SX_count_ReadWord") &&
            preview.Manifest.Contains("+0xFFC") && preview.Manifest.Contains("+0x80"), "generated interfaces");
        await planner.ApplyInterconnectAsync(root, snap, [], ips: ips);
        var saved = await planner.ReadAsync(root);
        Check(saved.CanEdit && saved.Interconnect!.Ips.SequenceEqual(ips) && !saved.Interconnect.NeedsIpRefresh &&
            !saved.VerilogPorts.Any(p => p.Name == "local_int"), "roundtrip without original files or physical interrupt pad");
        var main = Path.Combine(root, "src/main.c");
        var source = (await File.ReadAllTextAsync(main)).ReplaceLineEndings("\n");
        var driver = """
            #include <stddef.h>
            _Static_assert(offsetof(SX_regs_Registers, word0) == 0x3c0, "RW");
            _Static_assert(offsetof(SX_regs_Registers, word1) == 0x44, "WO");
            _Static_assert(offsetof(SX_regs_Registers, word2) == 0xffc, "RO");
            _Static_assert(offsetof(SX_regs_Registers, word3) == 0x2c, "module");
            _Static_assert(offsetof(SX_regs_Registers, events) == 0x80, "status");
            volatile uint32_t events, last_count;
            #ifdef SX_regs_IRQn
            void SX_regs_ISR(void)
            {
                if (SX_regs_IrqSources() & SX_hit_MASK) {
                    SX_hit_Clear();
                    ++events;
                }
            }
            #endif
            int main(void)
            """;
        var sample = source.Replace("int main(void)", driver).Replace("    while (1)\n    {\n    }", """
                uint32_t value;
                if (SX_regs_Write(2u, 1u) || SX_regs_Read(1u, &value)) return 1;
                if (!SX_count_WriteWord(0u)) return 2;
                SX_hit_Clear();
            #ifdef SX_regs_IRQn
                SX_regs_EnableIrq();
                INT_EnableIntGlobal();
            #endif
                if (!SX_regs_Write(1u, 1u)) return 3;
                while (1)
                {
                    if (SX_count_ReadWord(&value)) last_count = value;
                }
            """);
        Check(sample.Contains("SX_count_ReadWord(&value)"), "C layout and callback test installed");
        await File.WriteAllTextAsync(main, sample);
        await VerifyAsync(catalog, output, root, irq, options.Contains("--build"), false);
    }

    private static async Task VerifyAsync(ToolsetCatalog catalog, string output, string root, bool irq, bool build, bool multi, bool gpio = false, string? mode = null)
    {
        var tb = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "open.v"));
        var flags = gpio ? "`define GPIO_MULTI\n`define NO_IRQ\n" : multi ? "`define MULTI\n" : irq ? "" : "`define NO_IRQ\n";
        if (mode != null)
        {
            flags = $"`define {mode}\n" + flags;
        }
        await File.WriteAllTextAsync(Path.Combine(root, "sim/tb_user_logic.v"), flags + tb);
        var engine = new HdlSimulationEngine(catalog);
        var settings = (await engine.ReadSettingsAsync(root)) with
        {
            TestbenchTop = "tb_open",
            DurationNanoseconds = 20_000,
            WaveformSignals = irq ? ["irq", "rd", "ready", "err", "addr"] : ["rd", "ready", "err", "addr"]
        };
        await engine.SaveSettingsAsync(root, settings);
        var sim = await engine.RunAsync(root, settings);
        Check((await File.ReadAllTextAsync(sim.LogPath)).Contains("OPEN_IP_OK"), "RTL decode, permissions, events, reset");
        if (build)
        {
            await BuildAsync(catalog, output, root, mode);
        }
    }

    private static async Task BuildAsync(ToolsetCatalog catalog, string output, string root, string? mode, bool allLayouts = false)
    {
        var result = await new BuildService(catalog) { CompareAllAg32Layouts = allLayouts }.BuildAsync(root);
        await File.WriteAllTextAsync(Path.Combine(output, "joint.log"), result.Log);
        if (!result.Success)
        {
            Check(!File.Exists(Path.Combine(root, ".build/ag32-logic/receipt.json")), "no image receipt on failure");
            throw new InvalidOperationException("Joint build failed. See " + Path.Combine(output, "joint.log"));
        }
        Check(result.Success && result.Log.Contains("片内逻辑时序") && result.Log.Contains("片内逻辑资源"), "joint build");
        await new Ag32NativeBuildService(catalog).RequireImageAsync(root);
        if (mode != null)
        {
            var blocks = mode is "FULL_BANK" or "HYBRID" or "HYBRID_V3" ? 1 : 0;
            if (allLayouts)
            {
                await FabricChecks.CheckFirstPassAsync(root, null, true);
            }
            else
            {
                await CheckStorageAsync(root, result.Log, blocks);
            }
        }
        var report = await File.ReadAllTextAsync(Path.Combine(root, ".build/ag32-logic/latest/coverage.rpt"));
        Check(report.Contains("coverage: 100.0%") && !report.Contains("Uncovered connection:"), "full timing coverage");
    }

    internal static Task CheckStorageAsync(string root, string log, int blocks) =>
        CheckRoutedStorageAsync(Path.Combine(root, ".build/ag32-logic/latest"), log, blocks);

    internal static async Task CheckRoutedStorageAsync(string run, string log, int blocks)
    {
        var routed = await File.ReadAllLinesAsync(Path.Combine(run, "pins_routed.v"));
        Check(routed.Count(l => l.TrimStart().StartsWith("alta_bram9k ", StringComparison.Ordinal)) == blocks &&
            log.Contains($"BRAM {blocks}"), $"routed M9K usage matches resource summary ({blocks})");
        if (blocks > 0)
        {
            var ram = routed.SkipWhile(l => !l.TrimStart().StartsWith("alta_bram9k ", StringComparison.Ordinal))
                .TakeWhile(l => !l.StartsWith("defparam", StringComparison.Ordinal)).ToArray();
            Check(ram.Any(l => l.Contains(".Clk0(bus_clk)")) && ram.Any(l => l.Contains(".Clk1(bus_clk)")) &&
                routed.Any(l => l.Contains("bus_clk_gclk(")), "both routed memory clocks use BUSCLK");
        }
    }

    internal static void Check(bool ok, string label)
    {
        if (!ok)
        {
            throw new InvalidOperationException(label);
        }
        Console.WriteLine("PASS " + label);
    }
}
