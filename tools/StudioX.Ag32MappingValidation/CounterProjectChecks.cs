using System.Text.RegularExpressions;
using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;
using StudioX.Packages;

internal static class CounterProjectChecks
{
    internal static async Task RunAsync(string toolsets, string directory, string archive)
    {
        var output = Path.GetFullPath(directory);
        if (Path.Exists(output))
        {
            throw new IOException("Use a new validation directory.");
        }
        Directory.CreateDirectory(output);
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        var catalog = new ToolsetCatalog(Path.GetFullPath(toolsets));
        var planner = new Ag32PinPlanService(catalog);
        var builder = new BuildService(catalog, userDataDirectory: Path.Combine(output, "data"));
        var native = new Ag32NativeBuildService(catalog);
        var failures = new List<Exception>();

        // 只把单比特功能信号接到封装脚。计数器必须通过真实的终值行为被观察到。
        await CheckAsync("采样触发 test", "sample_strobe", "minimal", "sample_now", 2, 28, """
            module user_logic (
                input wire sys_clock,
                input wire bus_clock,
                input wire resetn,
                input wire stop,
                output reg sample_now
            );
                parameter [27:0] LAST_SAMPLE = 175000001;
                reg [27:0] phase;
                wire due = phase == LAST_SAMPLE;
                always @(posedge sys_clock or negedge resetn) begin
                    if (!resetn) begin
                        phase <= 0;
                        sample_now <= 0;
                    end else begin
                        sample_now <= due;
                        if (due) phase <= 0;
                        else phase <= phase + 1;
                    end
                end
            endmodule
            """);
        await CheckAsync("frame_sync", "epoch_prescaler", "freertos-mcu", "frame_phase", 21, 36, """
            module user_logic (
                input wire sys_clock,
                input wire bus_clock,
                input wire resetn,
                input wire stop,
                output wire frame_phase
            );
                frame_divider divider(.clock(sys_clock), .clear(~resetn), .polarity(frame_phase));
            endmodule
            """, """
            module frame_divider(input wire clock, input wire clear, output reg polarity);
                reg [35:0] elapsed;
                localparam [35:0] END_OF_FRAME = 36'd37000000001;
                always @(posedge clock or posedge clear) begin
                    if (clear) begin
                        elapsed <= 36'b0;
                        polarity <= 1'b0;
                    end else if (elapsed == END_OF_FRAME) begin
                        elapsed <= 36'b0;
                        polarity <= ~polarity;
                    end else begin
                        elapsed <= 1'b1 + elapsed;
                    end
                end
            endmodule
            """);
        if (failures.Count > 0)
        {
            throw new AggregateException(failures);
        }

        async Task CheckAsync(string folder, string name, string template, string port, int pin, int width,
            string top, string? divider = null)
        {
            var root = Path.Combine(output, folder);
            var manifest = await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", template, name, root,
                enableAg32Logic: true);
            await File.WriteAllTextAsync(Path.Combine(root, "logic/user_logic.v"), top);
            if (divider is not null)

            {
                await File.WriteAllTextAsync(Path.Combine(root, "logic/frame_divider.v"), divider);
            }
            var plan = await planner.ReadAsync(root);
            if (plan.Clocks.SysMhz != 200)
            {
                throw new InvalidDataException("Expected default 200 MHz clock.");
            }
            await planner.ApplyAsync(root, plan, [new(port, pin, "OUTPUT")], plan.Clocks);
            var files = Directory.GetFiles(Path.Combine(root, "logic"), "*.v").Append(Path.Combine(root, "logic/pins.ve"));
            var hashes = new Dictionary<string, string>();
            foreach (var file in files)
            {
                hashes[file] = await Ag32NativeBuildService.HashAsync(file, default);
            }
            var result = await builder.BuildAsync(root);
            var log = Path.Combine(output, name + ".log");
            await File.WriteAllTextAsync(log, result.Log);
            foreach (var (file, hash) in hashes)

            {
                if (hash != await Ag32NativeBuildService.HashAsync(file, default))

                {
                    throw new InvalidDataException("Build changed " + file);
                }
            }
            // 两个工程独立运行，即使一个未触发前瞻，也保留另一个工程的实测结果。
            try
            {
                if (!result.Success)
                {
                    throw new InvalidDataException("Joint build failed. See " + log);
                }
                await builder.RequireCurrentArtifactsAsync(root, manifest, result);
                var image = await native.RequireImageAsync(root);
                var run = Path.GetDirectoryName(image.Path)!;
                var original = Path.Combine(run, "original-route");
                var route = await File.ReadAllTextAsync(Path.Combine(run, "supra.log"));
                var timing = await Ag32NativeTiming.ReadAsync(run, route, true, default);
                timing.RequirePassing(run);
                if (!Directory.Exists(original))

                {
                    throw new InvalidDataException("Ordinary route passed without triggering lookahead. " + timing.Summary);
                }
                var baseline = await Ag32NativeTiming.ReadAsync(original,
                    await File.ReadAllTextAsync(Path.Combine(original, "supra.log")), true, default);
                timing.RequireSameClockPaths(baseline);
                if (await Ag32NativeBuildService.HashAsync(Path.Combine(original, "studiox-clocks.sdc"), default) !=
                    await Ag32NativeBuildService.HashAsync(Path.Combine(run, "studiox-clocks.sdc"), default) ||
                    timing.Uncovered.Except(baseline.Uncovered, StringComparer.Ordinal).Any())

                {
                    throw new InvalidDataException("Constraints or timing coverage changed.");
                }
                var final = route.LastIndexOf("*** Post Routing Timing Report ***", StringComparison.Ordinal);
                if (final < 0 || !Regex.IsMatch(route[final..], @"User constraint:\s*200(?:\.0+)?MHz,[^\n]*Clock:\s*pll_inst\|clkout0\b") ||
                    timing.Margin is not >= 0 || timing.Setup <= baseline.Setup)

                {
                    throw new InvalidDataException("No 200 MHz timing improvement. " + timing.Summary);
                }
                var mapper = await File.ReadAllTextAsync(Path.Combine(run, "mapper.log"));
                if (!mapper.Contains("SX_COUNTER_LOOKAHEAD", StringComparison.Ordinal))

                {
                    throw new InvalidDataException("Winning netlist did not use counter lookahead. " + timing.Summary);
                }
                var resources = Ag32NativeTiming.Resources(route);
                if (resources == null || resources.Ff <= width)

                {
                    throw new InvalidDataException("Routed design lacks counter state.");
                }
                Console.WriteLine($"PASS {name} {width}-bit · 200 MHz · original setup {baseline.Setup} ns · " +
                    $"{timing.Summary}\n{resources} · {image.ByteCount} bytes · {image.Sha256}");
            }
            catch (Exception ex) when (ex is InvalidDataException or StudioXException)
            {
                Console.WriteLine($"FAIL {name} · {ex.Message}");
                failures.Add(new InvalidDataException(name + " · " + log, ex));
            }
        }
    }
}
