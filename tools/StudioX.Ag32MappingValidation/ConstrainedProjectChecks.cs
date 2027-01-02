using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;
using StudioX.Packages;
using static StudioX.Engine.Ag32SoftIpKind;

internal static class ConstrainedProjectChecks
{
    private const string UserSdc = "logic/pads.sdc";
    private sealed record Design(string Name, Ag32SoftIp[] Ips, Ag32PinAssignment[] Pins, string? Sdc);
    private static readonly Ag32SoftIp Bank = new("regs", Registers, "AHB", 1, "local");

    // 只约束封装脚与寄存器间的片内传播。输出预算计入时钟插入延时，不改变 SYSCLK 的 5 ns 周期。
    private static readonly Design[] Designs =
    [
        new("pwm_ip",
            [new("drive", Pwm, "off", 5000, "pads") { Center = true, DeadTicks = 20 }, Bank],
            [new("ip_drive_high", 17, "OUTPUT"), new("ip_drive_low", 18, "OUTPUT")], null),
        new("compare_sdc", [],
            [new("serial_sample", 2, "INPUT"), new("observed", 21, "OUTPUT")],
            """
            set_max_delay -from [get_ports {serial_sample}] 5
            set_max_delay -to [get_ports {observed}] 9
            """),
        new("spi_sdc",
            [new("bus", Spi, "PAD", 9, "pads") { LeadTicks = 16, TailTicks = 10, ActiveTicks = 8, IdleTicks = 12 }, Bank],
            [new("ip_bus_miso", 2, "INPUT"), new("ip_bus_mosi", 11, "OUTPUT"),
             new("ip_bus_sck", 12, "OUTPUT"), new("ip_bus_cs", 13, "OUTPUT")],
            """
            set_max_delay -from [get_ports {ip_bus_miso}] 5
            set_max_delay -to [get_ports {ip_bus_mosi}] 9
            set_max_delay -to [get_ports {ip_bus_sck}] 9
            set_max_delay -to [get_ports {ip_bus_cs}] 9
            """)
    ];

    private const string Comparator = """
        module user_logic (
            input wire sys_clock,
            input wire bus_clock,
            input wire resetn,
            input wire stop,
            input wire serial_sample,
            output reg observed
        );
            reg sample_meta, sample_sync;
            reg [47:0] samples;
            wire [23:0] previous = samples[47:24];
            wire [23:0] current = samples[23:0];
            wire result_bit = current >= previous;
            always @(posedge sys_clock or negedge resetn) begin
                if (!resetn) begin
                    sample_meta <= 1'b0;
                    sample_sync <= 1'b0;
                    samples <= 48'b0;
                    observed <= 1'b0;
                end else begin
                    sample_meta <= serial_sample;
                    sample_sync <= sample_meta;
                    samples <= {samples[46:0], sample_sync};
                    observed <= result_bit;
                end
            end
        endmodule
        """;

    internal static async Task CreateAsync(string directory, string archive, string toolsets)
    {
        var output = Path.GetFullPath(directory);
        if (Path.Exists(output))
        {
            throw new IOException("Use a new validation directory.");
        }
        Directory.CreateDirectory(output);
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        var projects = new ProjectService();
        var catalog = new ToolsetCatalog(Path.GetFullPath(toolsets));
        var planner = new Ag32PinPlanService(catalog);
        var native = new Ag32NativeBuildService(catalog);
        foreach (var design in Designs)
        {
            var root = Path.Combine(output, design.Name);
            await projects.CreateAsync(pack, "AG32VF303CCT6", "minimal", design.Name, root, enableAg32Logic: true);
            if (design.Ips.Length == 0)

            {
                await File.WriteAllTextAsync(Path.Combine(root, "logic/user_logic.v"), Comparator);
            }
            else

            {
                await planner.ApplyInterconnectAsync(root, await planner.ReadAsync(root), [], ips: design.Ips);
            }
            var snapshot = await planner.ReadAsync(root);
            if (snapshot.Clocks.SysMhz != 200)
            {
                throw new InvalidDataException("Expected default 200 MHz clock.");
            }
            await planner.ApplyAsync(root, snapshot, design.Pins, snapshot.Clocks);
            if (design.Sdc is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(root, UserSdc), design.Sdc + "\n");
                var settings = await native.ReadSettingsAsync(root);
                await native.SaveSettingsAsync(root, settings with
                {
                    SdcFiles = [UserSdc]
                });
            }
            Console.WriteLine(root);
        }
    }

    internal static async Task RunAsync(string toolsets, string directory, string archive)
    {
        var output = Path.GetFullPath(directory);
        await CreateAsync(output, archive, toolsets);
        var catalog = new ToolsetCatalog(Path.GetFullPath(toolsets));
        var builder = new BuildService(catalog, userDataDirectory: Path.Combine(output, "data"));
        var native = new Ag32NativeBuildService(catalog);
        var failures = new List<Exception>();
        foreach (var design in Designs)
        {
            var root = Path.Combine(output, design.Name);
            var log = Path.Combine(output, design.Name + ".log");
            try
            {
                var manifest = await ProjectService.ReadAsync(root);
                var settings = await native.ReadSettingsAsync(root);
                if (!settings.SdcFiles.SequenceEqual(design.Sdc == null ? Array.Empty<string>() : [UserSdc]) ||
                    !Ag32SoftIpDesign.Read(await File.ReadAllBytesAsync(Path.Combine(root, "logic/pins.ve"))).SequenceEqual(design.Ips))

                {
                    throw new InvalidDataException("Generated IP or SDC differs from the requested design.");
                }
                var sources = settings.Sources.Concat(settings.SdcFiles).Concat(["logic/pins.ve", "src/main.c", Ag32SystemSupport.HeaderPath]);
                if (design.Sdc != null)
                {
                    sources = sources.Append(Ag32NativeBuildSettings.RelativePath);
                }
                var before = sources.ToDictionary(file => file, file => Hash(Path.Combine(root, file)));
                var result = await builder.BuildAsync(root);
                await File.WriteAllTextAsync(log, result.Log);
                foreach (var (file, hash) in before)

                {
                    if (Hash(Path.Combine(root, file)) != hash)
                    {
                        throw new InvalidDataException("Build changed " + file);
                    }
                }
                if (!result.Success)
                {
                    throw new InvalidDataException("Joint build failed. See " + log);
                }
                await builder.RequireCurrentArtifactsAsync(root, manifest, result);
                var image = await native.RequireImageAsync(root);
                var run = Path.GetDirectoryName(image.Path)!;
                var route = await File.ReadAllTextAsync(Path.Combine(run, "supra.log"));
                var timing = await Ag32NativeTiming.ReadAsync(run, route, true, default);
                timing.RequirePassing(run, requireCoverage: true);
                var frequency = CheckSystemClock(route);
                var sdc = Path.Combine(run, "studiox-clocks.sdc");
                var actual = await File.ReadAllTextAsync(sdc);
                if (design.Sdc is not null && !actual.EndsWith("\n" + design.Sdc + "\n", StringComparison.Ordinal))

                {
                    throw new InvalidDataException("The requested pad constraints were not preserved.");
                }
                foreach (var pin in design.Pins)

                {
                    if (!actual.Contains($"[get_ports {{{pin.Function}}}]", StringComparison.Ordinal))

                    {
                        throw new InvalidDataException("Missing port timing constraint for " + pin.Function);
                    }
                }

                // 常规布局足够好或优化方案被拒绝时只验证最终结果，不能将其记作改进。
                var report = "original retained";
                var prior = Path.Combine(run, "original-route");
                if (Directory.Exists(prior))
                {
                    var baseline = await Ag32NativeTiming.ReadAsync(prior,
                        await File.ReadAllTextAsync(Path.Combine(prior, "supra.log")), true, default);
                    timing.RequireSameClockPaths(baseline);
                    if (Hash(sdc) != Hash(Path.Combine(prior, "studiox-clocks.sdc")) ||
                        baseline.Margin is null || timing.Setup < baseline.Setup || timing.Margin < baseline.Margin ||
                        timing.Setup == baseline.Setup && timing.Margin == baseline.Margin)

                    {
                        throw new InvalidDataException("Selected route changed constraints or failed to improve timing.");
                    }
                    report = $"original setup {baseline.Setup} ns, hold {baseline.Hold} ns";
                }
                Console.WriteLine($"PASS {design.Name} · SYSCLK 200 MHz · Fmax {frequency} MHz · {report} · " +
                    $"{timing.Summary}\n{timing.Critical}\n{Ag32NativeTiming.ResourceSummary(route)} · " +
                    $"{image.ByteCount} bytes · image {image.Sha256} · SDC {Hash(sdc)}");
            }
            catch (Exception ex) when (ex is InvalidDataException or StudioXException or IOException)
            {
                Console.WriteLine($"FAIL {design.Name} · {ex.Message}");
                failures.Add(new InvalidDataException(design.Name + " · " + log, ex));
            }
        }
        if (failures.Count > 0)
        {
            throw new AggregateException(failures);
        }
    }

    private static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

    private static decimal CheckSystemClock(string route)
    {
        var final = route.LastIndexOf("*** Post Routing Timing Report ***", StringComparison.Ordinal);
        var end = final < 0 ? -1 : route.IndexOf("Coverage report", final, StringComparison.Ordinal);
        if (end <= final)
        {
            throw new InvalidDataException("No final timing report.");
        }
        var table = route[final..end];
        var clock = Regex.Match(table,
            @"User constraint:\s*200(?:\.0+)?MHz,\s*Fmax:\s*([\d.]+)MHz,\s*Clock:\s*pll_inst\|clkout0\b");
        if (!clock.Success || !decimal.TryParse(clock.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var fmax) || fmax < 200)

        {
            throw new InvalidDataException("Missing or failing 200 MHz SYSCLK.");
        }
        foreach (var kind in new[] { "setup", "hold" })

        {
            if (!Regex.IsMatch(table, $@"(?m)^\s*Worst\s+{kind}:\s*-?[\d.]+,\s*with clock pll_inst\|clkout0\s*$"))

            {
                throw new InvalidDataException("Missing SYSCLK " + kind + " paths.");
            }
        }
        return fmax;
    }
}
