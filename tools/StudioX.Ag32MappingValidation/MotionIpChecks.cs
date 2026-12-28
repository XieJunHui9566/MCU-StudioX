using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;
using StudioX.Packages;
using static StudioX.Engine.Ag32SoftIpKind;

internal static class MotionIpChecks
{
    internal static async Task RunAsync(string tools, string directory, string archive, string[] options)
    {
        if (options.Any(o => o is not ("--triple" or "--gpio" or "--build")) ||
            options.Contains("--triple") && options.Contains("--gpio"))

        {
            throw new ArgumentException("Use --motion-ip <tools> <new output> <pack> [--triple | --gpio] [--build]");
        }
        var output = Path.GetFullPath(directory);
        if (Directory.Exists(output))
        {
            throw new IOException("Use a new validation directory.");
        }
        Directory.CreateDirectory(output);
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        var catalog = new ToolsetCatalog(Path.GetFullPath(tools));
        var planner = new Ag32PinPlanService(catalog);
        var root = Path.Combine(output, "编码器与PWM");
        await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "motion", root, enableAg32Logic: true);
        var snap = await planner.ReadAsync(root);
        Check(snap.Clocks.SysMhz == 200, "default SYSCLK 200 MHz");
        var bank = new Ag32SoftIp("regs", Registers, "AHB", 1, "local");
        var encoder = new Ag32SoftIp("axis", Encoder, "PAD", 8, "position") { Channels = 4, Divider = 16 };
        var pwm = new Ag32SoftIp("drive", Pwm, "axis.error0", 5000, "pads") { DeadTicks = 20, Center = true };
        void Reject(params Ag32SoftIp[] invalid)
        {
            try
            {
                Ag32PinPlanService.PreviewSoftIp(snap, [], invalid);
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP")
            {
                return;
            }
            throw new InvalidOperationException("Unsafe motion design accepted.");
        }
        Reject(encoder, bank, new("flag", Sync, "MCU", 2, "status.21"));
        Reject(encoder, pwm, bank, new("flag", Sync, "MCU", 2, "status.28"));
        Reject(encoder, pwm, bank, pwm with
        {
            Name = "second"
        });
        Reject(encoder, pwm with
        {
            Word = 1
        }, bank);
        Reject(encoder, pwm with
        {
            Parameter = 20
        }, bank);
        Reject(encoder with
        {
            Parameter = 1
        }, bank);
        Reject(encoder with
        {
            Channels = 5
        }, bank);
        Reject(encoder, pwm with
        {
            Source = "axis.error4"
        }, bank);
        Reject(encoder, pwm, bank, new("flag", Sync, "regs.0.17", 2, "local"));
        var split = Ag32PinPlanService.PreviewSoftIp(snap, [], [encoder, pwm,
            pwm with { Name = "same", Word = 1, DeadTicks = 33 },
            pwm with { Name = "edge", Word = 2, Center = false },
            pwm with { Name = "longer", Word = 3, Parameter = 5001 }, bank with { Parameter = 4 }]);
        Check(split.Manifest.Contains("Shared PWM counter · drive, same") &&
            split.Verilog.Split(".SHARED(1)").Length == 3, "share only matching period and alignment");
        Check(Ag32PinPlanService.PreviewSoftIp(snap, [], [encoder, pwm, bank with { Parameter = 2 },
            new("flag", Sync, "regs.1.31", 2, "local")]).Verilog.Contains("k == 0) ? 32'h0001ffff"), "only PWM words trimmed");
        var gpio = options.Contains("--gpio");
        if (gpio)
        {
            encoder = encoder with
            {
                Source = "MCU",
                Channels = 2
            };
            pwm = pwm with
            {
                Center = false,
                Parameter = 10000
            };
        }
        Ag32SoftIp[] ips = [encoder, pwm, bank];
        if (options.Contains("--triple"))

        {
            ips = [encoder, pwm, pwm with { Name = "drive2", Word = 1 }, pwm with { Name = "drive3", Word = 2 },
                bank with { Parameter = 3 }];
        }
        var preview = Ag32PinPlanService.PreviewSoftIp(snap, [], ips);
        await planner.ApplyInterconnectAsync(root, snap, [], ips: ips);
        snap = await planner.ReadAsync(root);
        Check(snap.Interconnect!.Ips.SequenceEqual(ips) && preview.Links.Length == (gpio ? 2 : 0) &&
              preview.Links.All(l => l.Width == 2 && l.RegisterWrite), "roundtrip");
        var pins = new List<Ag32PinAssignment>();
        for (var i = 0; !gpio && i < encoder.Channels; ++i)
        {
            pins.Add(new($"ip_axis_a{i}", i == 0 ? 2 : 9 + i * 2, "INPUT"));
            pins.Add(new($"ip_axis_b{i}", 10 + i * 2, "INPUT"));
        }
        pins.Add(new("ip_drive_high", 17, "OUTPUT"));
        pins.Add(new("ip_drive_low", 18, "OUTPUT"));
        var available = new Queue<int>(snap.Pins.Where(p => p.CanAssign && p.Number > 18).Select(p => p.Number));
        foreach (var item in ips.Where(p => p.Kind == Pwm && p.Word > 0))
        {
            pins.Add(new(item.Pin("high"), available.Dequeue(), "OUTPUT"));
            pins.Add(new(item.Pin("low"), available.Dequeue(), "OUTPUT"));
        }
        await planner.ApplyAsync(root, snap, pins, snap.Clocks);
        snap = await planner.ReadAsync(root);
        Check(snap.Assignments.Length == pins.Count && snap.Interconnect!.Ips.SequenceEqual(ips), "pad binding preserves all IPs");
        var main = Path.Combine(root, "src/main.c");
        var source = (await File.ReadAllTextAsync(main)).ReplaceLineEndings("\n");
        await File.WriteAllTextAsync(main, source.Replace("int main(void)", "volatile uint16_t positions[4];\nint main(void)")
            .Replace("    while (1)\n    {\n    }", """
                    SX_axis_Sample sample;
                    SX_drive_Stop();
                    /* Offline sample. Outputs remain disabled until explicitly armed. */
                    while (1)
                    {
                        for (uint32_t ch = 0; ch < SX_axis_CHANNELS; ++ch) {
                            if (!SX_axis_Read(ch, &sample) || !sample.valid || sample.error) {
                                SX_drive_Stop();
                                continue;
                            }
                            positions[ch] = sample.position;
                        }
                    }
                """));
        var testbench = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures/motion.v"));
        if (options.Contains("--triple"))
        {
            testbench = "`define TEST_THREE\n" + testbench;
        }
        if (gpio)
        {
            testbench = "`define TEST_GPIO\n" + testbench;
        }
        await File.WriteAllTextAsync(Path.Combine(root, "sim/tb_user_logic.v"), testbench);
        var engine = new HdlSimulationEngine(catalog);
        var settings = (await engine.ReadSettingsAsync(root)) with
        {
            DurationNanoseconds = 900000,
            WaveformSignals = ["ab", "high", "low", "rd", "dut.sx_ip_drive_cycle", "dut.sx_ip_drive_fault", "dut.sx_ip_axis_status"]
        };
        await engine.SaveSettingsAsync(root, settings);
        var simulation = await engine.RunAsync(root, settings);
        Check((await File.ReadAllTextAsync(simulation.LogPath)).Contains("MOTION_IP_OK"), "encoder + PWM RTL assertions");
        if (!options.Contains("--build"))
        {
            return;
        }
        var result = await new BuildService(catalog).BuildAsync(root);
        await File.WriteAllTextAsync(Path.Combine(output, "joint.log"), result.Log);
        Check(result.Success && result.Log.Contains("片内逻辑时序") && !result.Log.Contains("无可分析路径"),
            $"native joint build with setup and hold reports (see {Path.Combine(output, "joint.log")})");
        var report = await File.ReadAllTextAsync(Path.Combine(root, ".build/ag32-logic/latest/coverage.rpt"));
        Check(!report.Contains("Uncovered connection:") && report.Contains("coverage: 100.0%"), "full timing coverage");
    }

    private static void Check(bool valid, string label)
    {
        if (!valid)
        {
            throw new InvalidOperationException(label);
        }
        Console.WriteLine("PASS " + label);
    }
}
