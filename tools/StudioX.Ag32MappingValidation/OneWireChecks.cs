using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;
using StudioX.Packages;
using static StudioX.Engine.Ag32SoftIpKind;

internal static class OneWireChecks
{
    // 使用允许的最低整数 MHz，保留全部微秒计数与回读逻辑，避免在试用工程中生成超大波形。
    internal static async Task CheckHoldAsync(string tools, string project)
    {
        var catalog = new ToolsetCatalog(Path.GetFullPath(tools));
        using var work = new ToolWorkspace();
        var dir = work.DirectoryPath;
        Directory.CreateDirectory(Path.Combine(dir, ".studiox"));
        File.Copy(Path.Combine(project, ".studiox/project.json"), Path.Combine(dir, ".studiox/project.json"));
        File.Copy(Path.Combine(project, "logic/user_logic.v"), Path.Combine(dir, "logic.v"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures/onewire-hold.v"), Path.Combine(dir, "tb.v"));
        var settings = new HdlSimulationSettings(1, ["logic.v"], [], [], "tb.v", "tb_hold", 800_000_000)
        {
            WaveformSignals = ["dq", "spu", "done", "busy", "fault"]
        };
        var sim = await new HdlSimulationEngine(catalog).RunAsync(dir, settings);
        Check((await File.ReadAllTextAsync(sim.LogPath)).Contains("FULL_HOLD_OK"),
            "full 786432 us power hold, release guard, single completion, stuck-low inhibit");
    }

    internal static async Task CheckDriverAsync(string tools)
    {
        var compiler = await new ToolsetCatalog(Path.GetFullPath(tools)).ResolveAsync("pc.mingw", "1.0.0", "mingw-gcc-13.1.0", default);
        using var work = new ToolWorkspace();
        var dir = work.DirectoryPath;
        var driver = Ag32BuiltInIp.For(Ag32SoftIpKind.OneWire).Driver!.Replace("@BUS@", "SX_sensor").Replace("@BANK@", "SX_regs")
            .Replace("@WORD@", "2").Replace("@MHZ@", "200");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures/onewire-driver.c"), Path.Combine(dir, "test.c"));
        async Task Run(string executable, string[] arguments)
        {
            var result = await new ProcessRunner().RunAsync(new(executable, arguments, dir, TimeSpan.FromSeconds(30),
                ToolsetEnvironment.Create(compiler), RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
            {
                WriteDirectories = [dir]
            }, default);
            if (!result.Success)
            {
                throw new InvalidOperationException($"Exit {result.ExitCode}: {result.StandardError} {result.StandardOutput}");
            }
        }
        foreach (var power in new[] { "0", "1" })
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "driver.h"), driver.Replace("@POWER@", power));
            await Run(compiler.Tool("gcc"), ["-std=c11", "-Wall", "-Wextra", "-Werror", "test.c", "-o", "test.exe"]);
            await Run(Path.Combine(dir, "test.exe"), []);
            Check(true, $"ROM search, collisions, Match ROM, mixed power, bounded scan, SPU={power}");
        }
        Check(true, "DS18B20 commands, CRC, signed temperature, clock guard, errors and timeout across wrap");
    }

    internal static async Task RunAsync(string tools, string directory, string archive, string[] options)
    {
        if (options.Any(o => o is not ("--dual" or "--mixed" or "--power" or "--build")) || options.Count(o => o is "--dual" or "--mixed") > 1)

        {
            throw new ArgumentException("--one-wire <toolsets> <new output> <pack> [--dual | --mixed] [--power] [--build]");
        }
        var power = options.Contains("--power");
        var dual = options.Contains("--dual");
        var mixed = options.Contains("--mixed");
        var output = Path.GetFullPath(directory);
        if (Directory.Exists(output))
        {
            throw new IOException("Use a new validation directory.");
        }
        Directory.CreateDirectory(output);
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        var catalog = new ToolsetCatalog(Path.GetFullPath(tools));
        var planner = new Ag32PinPlanService(catalog);
        var root = Path.Combine(output, "单总线");
        await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "onewire", root, enableAg32Logic: true);
        var snap = await planner.ReadAsync(root);
        Check(snap.Clocks.SysMhz == 200, "default SYSCLK 200 MHz");
        var sensor = new Ag32SoftIp("sensor", OneWire, "PAD", 200, "pads") { Mode = 14, StrongPullup = power };
        var bank = new Ag32SoftIp("regs", Registers, "AHB", mixed ? 3 : dual ? 2 : 1, "local");
        var edge = new Ag32SoftIp("event1", Edge, "sensor.done", 1, "status.0");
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
            throw new InvalidOperationException("Invalid 1-Wire configuration accepted.");
        }
        Reject(sensor);
        Reject(bank with
        {
            StrongPullup = true
        }, sensor);
        Reject(bank, sensor with
        {
            Mode = 15
        });
        Reject(bank, sensor with
        {
            Parameter = 160
        });
        Reject(bank, sensor with
        {
            Source = "MCU"
        });
        Reject(bank, sensor with
        {
            Target = "local"
        });
        Reject(bank, sensor, sensor with
        {
            Name = "other"
        });
        Reject(bank, sensor, edge with
        {
            Source = "regs.0.0"
        });
        var ips = new List<Ag32SoftIp> { sensor, edge, bank };
        var pins = new List<Ag32PinAssignment> { new("ip_sensor_dq", 2, "INOUT") };
        if (dual)
        {
            ips.Add(sensor with
            {
                Name = "probe",
                Word = 1,
                Mode = 12,
                StrongPullup = false
            });
            pins.Add(new("ip_probe_dq", 10, "INOUT"));
        }
        if (mixed)
        {
            ips.Add(new("line", Uart485, "PAD", 1736, "pads")
            {
                Word = 1,
                LeadTicks = 40,
                TailTicks = 40
            });
            ips.Add(new("bus", Spi, "PAD", 9, "pads")
            {
                Word = 2,
                LeadTicks = 16,
                TailTicks = 10,
                ActiveTicks = 8,
                IdleTicks = 12
            });
            pins.Add(new("ip_line_rx", 10, "INPUT"));
            pins.Add(new("ip_bus_miso", 11, "INPUT"));
            foreach (var name in new[] { "line_tx", "line_de", "bus_mosi", "bus_sck", "bus_cs" })

            {
                pins.Add(new("ip_" + name, 9 + pins.Count, "OUTPUT"));
            }
        }
        if (power)
        {
            pins.Add(new("ip_sensor_spu", mixed ? 17 : dual ? 11 : 10, "OUTPUT"));
        }
        var preview = Ag32PinPlanService.PreviewSoftIp(snap, [], [.. ips]);
        Check(preview.Verilog.Contains("output wire ip_sensor_spu") == power &&
            preview.Header.Contains("SX_sensor_HAS_SPU " + (power ? 1 : 0)) &&
            preview.Header.Contains("SX_sensor_PollSearch"), "ROM search and optional SPU port");
        Check(preview.Verilog.Contains("inout wire ip_sensor_dq") && preview.Header.Contains("SX_sensor_TryReadByte") &&
            preview.Links.Length == 0, "dedicated bidirectional port and driver");
        await planner.ApplyInterconnectAsync(root, snap, [], ips: [.. ips]);
        snap = await planner.ReadAsync(root);
        try
        {
            await planner.ApplyAsync(root, snap, [new("ip_sensor_dq", 2, "OUTPUT")], snap.Clocks);
            throw new InvalidOperationException("Unidirectional DQ accepted.");
        }
        catch (StudioXException ex) when (ex.Code == "AG32_PIN_PLAN_CONFLICT" && ex.Message.Contains("ip_sensor_dq"))
        {
            Check(true, "reject output-only DQ");
        }
        if (power)
        {
            try
            {
                await planner.ApplyAsync(root, snap, [new("ip_sensor_spu", 10, "INPUT")], snap.Clocks);
                throw new InvalidOperationException("Input-only SPU accepted.");
            }
            catch (StudioXException ex) when (ex.Code == "AG32_PIN_PLAN_FUNCTION" && ex.Message.Contains("ip_sensor_spu"))
            {
                Check(true, "reject input-only SPU");
            }
        }
        await planner.ApplyAsync(root, snap, [.. pins], snap.Clocks);
        snap = await planner.ReadAsync(root);
        Check(snap.Assignments.Length == pins.Count && snap.Interconnect!.Ips.SequenceEqual(ips), "reopen");
        if (power)
        {
            var plain = ips.Select(ip => ip with { StrongPullup = false }).ToArray();
            try
            {
                Ag32PinPlanService.PreviewSoftIp(snap, [], plain);
                throw new InvalidOperationException("Silently dropped the SPU pin.");
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP" && ex.Message.Contains("ip_sensor_spu"))
            {
                Check(true, "must unassign SPU before removal");
            }
        }
        if (dual)
        {
            var original = snap.Clocks;
            await planner.ApplyAsync(root, snap, [.. pins], new(8, 160, 80));
            snap = await planner.ReadAsync(root);
            Check(snap.Interconnect!.Ips.Count(p => p.Kind == OneWire && p.Parameter == 160) == 2 &&
                (await File.ReadAllTextAsync(Path.Combine(root, "logic/user_logic.v"))).Split(".MHZ(160)").Length == 3, "clock follows pin plan");
            await planner.ApplyAsync(root, snap, [.. pins], original);
            snap = await planner.ReadAsync(root);
            Check(snap.Interconnect!.Ips.SequenceEqual(ips), "clock restored");
        }
        var main = Path.Combine(root, "src/main.c");
        var sample = (await File.ReadAllTextAsync(main)).ReplaceLineEndings("\n").Replace("int main(void)", """
            /* Set request after checking the board. One scan per request. */
            volatile uint8_t request;
            volatile int result;
            SX_sensor_Reading sensors[8];
            SX_sensor_Scan scan;

            int main(void)
            """).Replace("    while (1)\n    {\n    }", """
                uint32_t previous = read_csr(mcycle);
                uint32_t ms = 0;
                while (1)
                {
                    const uint32_t period = SX_sensor_CLOCK_HZ / 1000u;
                    uint32_t elapsed = ((uint32_t)read_csr(mcycle) - previous) / period;
                    if (!elapsed) continue;
                    previous += elapsed * period;
                    ms += elapsed;
                    if (scan.active) {
                        result = SX_sensor_PollScan(&scan, ms);
                    } else if (request && SX_sensor_Discard() &&
                               SX_sensor_StartScan(&scan, sensors, 8u, ms)) {
                        request = 0;
                        result = SX_sensor_PENDING;
                    }
                    if (SX_event1_Read()) SX_event1_Clear();
                }
            """);
        Check(sample.Contains("SX_sensor_PollScan"), "C sample");
        await File.WriteAllTextAsync(main, sample);
        var bench = Path.Combine(root, "sim/tb_user_logic.v");
        var fixture = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures/onewire.v"));
        await File.WriteAllTextAsync(bench, (power ? "`define POWER\n" : "") +
            (dual ? "`define DUAL\n" : mixed ? "`define MIXED\n" : "") + fixture);
        var engine = new HdlSimulationEngine(catalog);
        var settings = (await engine.ReadSettingsAsync(root)) with
        {
            DurationNanoseconds = power ? 6_600_000 : 4_100_000,
            TestbenchTop = "tb_wire",
            WaveformSignals = ["dq", .. (power ? new[] { "spu" } : Array.Empty<string>()), "device_low", "rd", "dut.sx_ip_sensor_drive_low", "dut.sx_ip_sensor_present",
                "dut.sx_ip_sensor_busy", "dut.sx_ip_sensor_done", "dut.sx_ip_sensor_fault", "dut.sx_ip_event1_out"]
        };
        await engine.SaveSettingsAsync(root, settings);
        var sim = await engine.RunAsync(root, settings);
        Check((await File.ReadAllTextAsync(sim.LogPath)).Contains("WIRE_IP_OK"), "1-Wire RTL assertions");
        if (!options.Contains("--build"))
        {
            return;
        }
        var result = await new BuildService(catalog).BuildAsync(root);
        await File.WriteAllTextAsync(Path.Combine(output, "joint.log"), result.Log);
        Check(result.Success && result.Log.Contains("片内逻辑时序"), "joint build");
        await new Ag32NativeBuildService(catalog).RequireImageAsync(root);
        var report = await File.ReadAllTextAsync(Path.Combine(root, ".build/ag32-logic/latest/coverage.rpt"));
        Check(!report.Contains("Uncovered connection:") && report.Contains("coverage: 100.0%"), "full timing coverage");
    }

    private static void Check(bool ok, string text)
    {
        if (!ok)
        {
            throw new InvalidOperationException(text);
        }
        Console.WriteLine("PASS " + text);
    }
}
