using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;
using StudioX.Packages;

internal static class LogicProjectChecks
{
    // 串行输入的不同历史位独立可变。数据、选择和比较操作数均由寄存器驱动，不借用计数器生成刺激。
    private static readonly (string Name, string Body)[] Designs =
    [
        ("compare24", """
            wire [23:0] previous = samples[47:24];
            wire [23:0] current = samples[23:0];
            wire result_bit = current >= previous;
            """),
        ("select16", """
            wire [15:0] channels = samples[15:0];
            wire [3:0] address = samples[19:16];
            wire result_bit = channels[address];
            """),
        ("parity_equal", """
            wire odd_parity = ^samples[23:0];
            wire repeated_word = samples[47:24] == samples[23:0];
            wire result_bit = odd_parity ^ repeated_word;
            """),
        ("priority8", """
            wire [7:0] request = samples[7:0];
            reg [2:0] winner;
            always @* begin
                if      (request[7]) winner = 3'd7;
                else if (request[6]) winner = 3'd6;
                else if (request[5]) winner = 3'd5;
                else if (request[4]) winner = 3'd4;
                else if (request[3]) winner = 3'd3;
                else if (request[2]) winner = 3'd2;
                else if (request[1]) winner = 3'd1;
                else                 winner = 3'd0;
            end
            wire result_bit = (|request) && (~^winner);
            """),
        ("barrel16", """
            reg [15:0] shifted;
            always @(posedge sys_clock or negedge resetn)
                if (!resetn) shifted <= 16'b0;
                else shifted <= samples[15:0] >> samples[19:16];
            wire result_bit = ^shifted;
            """)
    ];

    internal static async Task RunAsync(string toolsets, string directory, string archive)
    {
        var output = Path.GetFullPath(directory);
        await CreateAsync(output, archive, toolsets);
        var catalog = new ToolsetCatalog(Path.GetFullPath(toolsets));
        var builder = new BuildService(catalog, userDataDirectory: Path.Combine(output, "data"));
        var native = new Ag32NativeBuildService(catalog);
        var failures = new List<Exception>();
        foreach (var (name, _) in Designs)
        {
            var root = Path.Combine(output, name);
            var log = Path.Combine(output, name + ".log");
            try
            {
                var manifest = await ProjectService.ReadAsync(root, default);
                var sources = new[] { "logic/user_logic.v", "logic/pins.ve", "src/main.c" };
                var before = sources.ToDictionary(file => file, Hash);
                var result = await builder.BuildAsync(root);
                await File.WriteAllTextAsync(log, result.Log);
                foreach (var (file, hash) in before)

                {
                    if (Hash(file) != hash)
                    {
                        throw new InvalidDataException("Build changed " + file);
                    }
                }
                if (!result.Success)
                {
                    throw new InvalidDataException("Joint build failed. See " + log);
                }

                // 以本轮凭据定位最终布局，不依赖优化是否触发、候选目录名称或布局次数。
                await builder.RequireCurrentArtifactsAsync(root, manifest, result);
                var image = await native.RequireImageAsync(root);
                var run = Path.GetDirectoryName(image.Path)!;
                var route = await File.ReadAllTextAsync(Path.Combine(run, "supra.log"));
                var timing = await Ag32NativeTiming.ReadAsync(run, route, true, default);
                timing.RequirePassing(run);
                var final = route.LastIndexOf("*** Post Routing Timing Report ***", StringComparison.Ordinal);
                var end = final < 0 ? -1 : route.IndexOf("Coverage report", final, StringComparison.Ordinal);
                if (end <= final || timing.Margin is not >= 0)

                {
                    throw new InvalidDataException("Missing final setup/hold timing. " + timing.Summary);
                }
                var table = route[final..end];
                var clock = Regex.Match(table,
                    @"User constraint:\s*200(?:\.0+)?MHz,\s*Fmax:\s*([\d.]+)MHz,\s*Clock:\s*pll_inst\|clkout0\b");
                if (!clock.Success || !decimal.TryParse(clock.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var fmax) || fmax < 200)

                {
                    throw new InvalidDataException("Missing or failing 200 MHz SYSCLK. " + timing.Summary);
                }
                foreach (var kind in new[] { "setup", "hold" })

                {
                    if (!Regex.IsMatch(table, $@"(?m)^\s*Worst\s+{kind}:\s*-?[\d.]+,\s*with clock pll_inst\|clkout0\s*$"))

                    {
                        throw new InvalidDataException("Missing SYSCLK " + kind + " paths.");
                    }
                }
                Console.WriteLine($"PASS {name} · SYSCLK 200 MHz · Fmax {fmax} MHz · {timing.Summary}\n" +
                    $"{Ag32NativeTiming.ResourceSummary(route)} · {image.ByteCount} bytes · {image.Sha256}");
            }
            catch (Exception ex) when (ex is InvalidDataException or StudioXException or IOException)
            {
                Console.WriteLine($"FAIL {name} · {ex.Message}");
                failures.Add(new InvalidDataException(name + " · " + log, ex));
            }

            string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, file))));
        }
        if (failures.Count > 0)
        {
            throw new AggregateException(failures);
        }
    }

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
        var planner = new Ag32PinPlanService(new ToolsetCatalog(Path.GetFullPath(toolsets)));
        foreach (var (name, body) in Designs)
        {
            var root = Path.Combine(output, name);
            await projects.CreateAsync(pack, "AG32VF303CCT6", "minimal", name, root, enableAg32Logic: true);
            await File.WriteAllTextAsync(Path.Combine(root, "logic/user_logic.v"), $$"""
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
                    {{body.Replace("\n", "\n    ")}}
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
                """);
            var plan = await planner.ReadAsync(root);
            if (plan.Clocks.SysMhz != 200)
            {
                throw new InvalidDataException("Expected default 200 MHz clock.");
            }
            await planner.ApplyAsync(root, plan, [new("serial_sample", 2, "INPUT"), new("observed", 21, "OUTPUT")], plan.Clocks);
            Console.WriteLine(root);
        }
    }
}
