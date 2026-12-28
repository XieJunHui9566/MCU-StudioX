using System.Text.RegularExpressions;
using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;
using StudioX.Packages;
using static StudioX.Engine.Ag32SoftIpKind;

/// <summary>在同一物理器件上覆盖全部九类积木，分别占满控制字、状态读回和四种串行/运动接口。</summary>
internal static class FabricChecks
{
    // 含 M9K 时还要跑完整的 1 ms 单总线复位和存在检测，RTL 和布线后共用上限。
    internal const long StoreDurationNs = 1_800_000;

    internal static async Task RunAsync(string tools, string directory, string archive, string[] options)
    {
        var allLayouts = options.Contains("--all-layouts");
        if (options.Any(o => o is not ("--wide" or "--build" or "--linear" or "--store" or "--all-layouts")) ||
            allLayouts && !(options.Contains("--store") && options.Contains("--build")))

        {
            throw new ArgumentException("Use [--wide] [--linear] [--store] [--build]. --all-layouts requires --store --build.");
        }
        var wide = options.Contains("--wide");
        var store = options.Contains("--store");
        var blocks = store ? 1 : 0;
        var output = Path.GetFullPath(directory);
        if (Directory.Exists(output))
        {
            throw new IOException("Use a new validation directory.");
        }
        Directory.CreateDirectory(output);
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        var catalog = new ToolsetCatalog(Path.GetFullPath(tools));
        var planner = new Ag32PinPlanService(catalog);
        var root = Path.Combine(output, "组合互联");
        await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "fabric", root, enableAg32Logic: true);
        var snap = await planner.ReadAsync(root);
        Check(snap.Clocks.SysMhz == 200, "default 200 MHz");
        Ag32SoftIp[] ips = [
            new("key", Sync, "MCU", 3, "local"),
            new("filter", Debounce, "key.out", wide ? 16777216 : 65, "status.23"),
            new("event1", Edge, "filter.out", 3, "status.24"),
            new("axis", Ag32SoftIpKind.Encoder, "PAD", wide ? 256 : 8, "position") { Channels = 4, Divider = wide ? 4096 : 16 },
            new("drive", Pwm, "axis.error0", wide ? 65535 : 5000, "pads") { Center = true, DeadTicks = wide ? 255 : 20 },
            new("line", Uart485, "PAD", wide ? 65535 : 1736, "pads") { Word = 1, Mode = 1, LeadTicks = wide ? 4095 : 40, TailTicks = 40 },
            new("bus", Spi, "PAD", 24, "pads") { Word = 2, Mode = 3, ActiveTicks = wide ? 4095 : 8,
                IdleTicks = wide ? 4094 : 12, LeadTicks = 16, TailTicks = 10 },
            new("sensor", OneWire, "PAD", 200, "pads") { Word = 3, Mode = 14, StrongPullup = true },
            new("regs", Registers, "AHB", store ? 16 : 4, "local")
        ];
        var preview = Ag32PinPlanService.PreviewSoftIp(snap, [], ips);
        Check(ips.All(p => p.Definition.Layout is { FormatVersion: 3, Binding: not null }) &&
            preview.Estimate is { Unknown: 0, Lut: > 0 } && preview.Estimate.M9k == blocks &&
            preview.Registers.Contains("opcode[10:8]") && preview.Registers.Contains("position[15:0]") &&
            !preview.Header.Contains("@BUS@"), "format 3 packages, drivers, estimates and fields");
        Check(preview.Links is [{ RegisterWrite: true }] && preview.Manifest.Contains("+0x0C") &&
            preview.Header.Contains("SX_regs_Registers"), "register layout, single registered GPIO");
        await planner.ApplyInterconnectAsync(root, snap, [], ips: ips);
        snap = await planner.ReadAsync(root);
        var available = new Queue<int>(snap.Pins.Where(p => p.CanAssign && (p.Number == 2 || p.Number >= 10))
            .Select(p => p.Number).Order());
        // 默认先分配输出和双向脚，避免把三个 SPI 输出和 DQ 挤在同一组 IO。
        // --linear 复现按声明顺序从小到大分配的拥挤布局，不修改任何用户工程。
        var ports = snap.VerilogPorts.Where(p => p.Name.StartsWith("ip_", StringComparison.Ordinal) && p.Name != "ip_key_in");
        if (!options.Contains("--linear"))
        {
            ports = ports.OrderBy(p => p.Direction == "INPUT");
        }
        var pads = ports
            .Select(p => new Ag32PinAssignment(p.Name, available.Dequeue(), p.Direction)).ToArray();
        Check(pads.Length == 19, $"19 physical pins, found {pads.Length}");
        await planner.ApplyAsync(root, snap, pads, snap.Clocks);
        var saved = await planner.ReadAsync(root);
        Check(saved.CanEdit && saved.Interconnect!.Ips.SequenceEqual(ips), "roundtrip");
        var main = Path.Combine(root, "src/main.c");
        var source = (await File.ReadAllTextAsync(main)).ReplaceLineEndings("\n");
        var sample = source.Replace("int main(void)", """
            #include <stddef.h>
            _Static_assert(offsetof(SX_regs_Registers, events) == 0x10, "AHB status offset");
            volatile uint32_t snapshot[SX_regs_WORDS + 1u];
            int main(void)
            """).Replace("    while (1)\n    {\n    }", """
                /* Read only. Verify board wiring before enabling any output. */
                while (1)
                {
                    for (uint32_t index = 0; index < SX_regs_WORDS; ++index) {
                        uint32_t value;
                        if (SX_regs_Read(index, &value)) snapshot[index] = value;
                    }
                    snapshot[SX_regs_WORDS] = SX_regs_Status();
                }
            """);
        Check(sample.Contains("SX_regs_Read"), "C layout test installed");
        await File.WriteAllTextAsync(main, sample);
        var tb = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures/fabric.v"));
        var defines = (wide ? "`define WIDE\n" : "") + (store ? "`define FABRIC_STORE\n" : "");
        await File.WriteAllTextAsync(Path.Combine(root, "sim/tb_user_logic.v"), defines + tb);
        var engine = new HdlSimulationEngine(catalog);
        var settings = (await engine.ReadSettingsAsync(root)) with
        {
            TestbenchTop = "tb_fabric",
            DurationNanoseconds = store ? StoreDurationNs : wide ? 750_000 : 100_000,
            WaveformSignals = ["key", "rd", "ready", "err", "de", "tx", "dq", "spu", "sck", "cs", "high", "low"]
        };
        await engine.SaveSettingsAsync(root, settings);
        var sim = await engine.RunAsync(root, settings);
        Check((await File.ReadAllTextAsync(sim.LogPath)).Contains("FABRIC_OK"), "all nine IPs, AHB isolation, reset and W1C");
        if (!options.Contains("--build"))
        {
            return;
        }
        var result = await new BuildService(catalog) { CompareAllAg32Layouts = allLayouts }.BuildAsync(root);
        await File.WriteAllTextAsync(Path.Combine(output, "joint.log"), result.Log);
        if (!result.Success)
        {
            try
            {
                await new Ag32NativeBuildService(catalog).RequireImageAsync(root);
                throw new InvalidOperationException("Failed build retained a downloadable image.");
            }
            catch (StudioXException ex) when (ex.Code == "AG32_LOGIC_STALE")
            {
                Check(true, "failed route cannot be downloaded");
            }
        }
        Check(result.Success && result.Log.Contains("片内逻辑时序") && result.Log.Contains("片内逻辑资源 · 切片 "), "joint build and fabric usage");
        await new Ag32NativeBuildService(catalog).RequireImageAsync(root);
        if (allLayouts)
        {
            await CheckLayoutsAsync(root);
        }
        else
        {
            await OpenIpChecks.CheckStorageAsync(root, result.Log, blocks);
        }
        var report = await File.ReadAllTextAsync(Path.Combine(root, ".build/ag32-logic/latest/coverage.rpt"));
        Check(report.Contains("coverage: 100.0%") && !report.Contains("Uncovered connection:"), "full timing coverage");
    }

    // 正式位流只保留胜出的布局。读每份实际布线报告，防止一份合格结果掩盖其余种子失败。
    internal static async Task CheckLayoutsAsync(string root)
    {
        var project = await ProjectService.ReadAsync(root);
        var pins = PathBoundary.Resolve(root, project.Logic!.PinMapFile);
        var ips = Ag32SoftIpDesign.Read(await File.ReadAllBytesAsync(pins));
        Check(ips.Length == 9 && ips.Select(ip => ip.Kind).Distinct().Count() == 9 &&
            ips.All(ip => ip.Kind != Open) && ips.Any(ip => ip.Kind == OneWire && ip.StrongPullup) &&
            ips.Any(ip => ip.Kind == Registers && ip.Parameter == 16), "nine dedicated IPs, SPU and 16 AHB words");
        await CheckFirstPassAsync(root, 100m, true);
    }

    internal static async Task CheckFirstPassAsync(string root, decimal? storeMhz, bool highEffort)
    {
        var blocks = storeMhz.HasValue ? 1 : 0;
        // 与九核专项使用同一条 100 ps 回归线。日常构建的时序判定不变。
        const decimal minimumMarginNs = 0.100m;
        var latest = Path.Combine(root, ".build/ag32-logic/latest");
        if (Directory.EnumerateDirectories(latest, "rejected-*").Any())

        {
            throw new InvalidDataException("A failed attempt was retried. First-pass layouts are required.");
        }
        var missing = new HashSet<int> { 666, 888, 321 };
        var tight = new List<string>();
        var margins = new List<(int Seed, decimal Setup, decimal Hold)>();
        foreach (var run in Directory.GetDirectories(latest, "*-route").Prepend(latest))
        {
            var script = (await File.ReadAllTextAsync(Path.Combine(run, "route.tcl"))).ReplaceLineEndings();
            var seed = missing.SingleOrDefault(s =>
                Ag32NativeScripts.PlaceAndRoute(highEffort, s, singlePass: true).ReplaceLineEndings() == script);
            var log = await File.ReadAllTextAsync(Path.Combine(run, "supra.log"));
            if (!missing.Remove(seed) || !Regex.IsMatch(log, $@"(?m)^> set_seed_rand {seed}\r?$") ||
                Regex.Count(log, @"(?m)^> place_and_route_design\b") != 1 ||
                !Regex.IsMatch(log, @"(?m)^> place_and_route_design -quiet -retry 0\r?$"))

            {
                throw new InvalidDataException($"Missing, duplicate or retried layout in {run}");
            }
            var timing = await Ag32NativeTiming.ReadAsync(run, log, true, default, storeMhz);
            timing.RequirePassing(run, true);
            margins.Add((seed, timing.Setup!.Value, timing.Hold!.Value));
            if (timing.Margin < minimumMarginNs)

            {
                tight.Add($"seed {seed} · {timing.Summary} · {timing.Critical}");
            }
            var final = log.LastIndexOf("*** Post Routing Timing Report ***", StringComparison.Ordinal);
            Check(final >= 0 && Regex.IsMatch(log[final..], @"User constraint:\s*200(?:\.0+)?MHz,[^\n]*Clock:\s*pll_inst\|clkout0\b"),
                $"seed {seed} first pass SYSCLK 200 MHz · {timing.Summary}");
            var usage = Ag32NativeTiming.ResourceSummary(log) ?? throw new InvalidDataException(run);
            await OpenIpChecks.CheckRoutedStorageAsync(run, usage, blocks);
            Console.WriteLine(usage);
        }
        if (missing.Count > 0)
        {
            throw new InvalidDataException("Missing layout seeds " + string.Join(", ", missing));
        }
        // 分开记录建立、保持及选版实际用的较小值。单看极差会把最佳布局变好误判为退步。
        ReportRange("setup", margins.Select(m => (m.Seed, m.Setup)));
        ReportRange("hold", margins.Select(m => (m.Seed, m.Hold)));
        ReportRange("limiting margin", margins.Select(m => (m.Seed, Math.Min(m.Setup, m.Hold))));
        if (tight.Count > 0)

        {
            throw new InvalidDataException($"First-pass setup or hold below {minimumMarginNs * 1000:0} ps\n" + string.Join("\n", tight));
        }
        Console.WriteLine($"PASS all three first-pass layouts at 200 MHz with {blocks} M9K and at least {minimumMarginNs * 1000:0} ps margin");

        static void ReportRange(string name, IEnumerable<(int Seed, decimal Ns)> layouts)
        {
            var sorted = layouts.OrderBy(m => m.Ns).ThenBy(m => m.Seed).ToArray();
            var (seed, min) = sorted[0];
            var max = sorted[^1].Ns;
            Console.WriteLine($"First-pass {name} · min {min * 1000:0} ps (seed {seed}) · max {max * 1000:0} ps · spread {(max - min) * 1000:0} ps");
        }
    }

    private static void Check(bool ok, string description)
    {
        if (!ok)
        {
            throw new InvalidOperationException(description);
        }
        Console.WriteLine("PASS " + description);
    }
}
