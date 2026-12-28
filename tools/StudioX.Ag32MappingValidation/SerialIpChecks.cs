using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;
using StudioX.Packages;
using static StudioX.Engine.Ag32SoftIpKind;

internal static class SerialIpChecks
{
    internal static async Task CheckUpgradeAsync(string tools, string prior, string scratch, bool unsafePwm)
    {
        var original = Path.GetFullPath(prior);
        var copy = Path.GetFullPath(scratch);
        if (Directory.Exists(copy) || Path.GetRelativePath(original, copy).Split(Path.DirectorySeparatorChar)[0] != ".." &&
            string.Equals(Path.GetPathRoot(original), Path.GetPathRoot(copy), StringComparison.OrdinalIgnoreCase))

        {
            throw new IOException("Use a new validation directory outside the original project.");
        }
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in Directory.EnumerateFiles(original, "*", options))
        {
            var dest = Path.Combine(copy, Path.GetRelativePath(original, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest);
        }
        var catalog = new ToolsetCatalog(Path.GetFullPath(tools));
        var planner = new Ag32PinPlanService(catalog);
        var snapshot = await planner.ReadAsync(copy);
        var plan = snapshot.Interconnect!;
        Check(plan?.NeedsIpRefresh == true && plan.UnsafePwm == unsafePwm, "detected original templates");
        // 只在内存里改动一个模块，混挂时也必须保留用户对任一模块的修改。
        var source = await File.ReadAllTextAsync(Path.Combine(copy, "logic/user_logic.v"));
        foreach (var kind in plan!.Ips.Select(ip => ip.Kind).Distinct())
        {
            var module = kind switch
            {
                Uart485 => "sx_ip_uart485",
                Ag32SoftIpKind.Encoder => "sx_ip_quad_channel",
                Pwm => "sx_ip_pwm",
                OneWire => "sx_ip_onewire",
                _ => null
            };
            if (module == null)
            {
                continue;
            }
            var edited = source.Replace($"module {module} #", $"module {module} /* user */ #", StringComparison.Ordinal);
            Check(edited != source, $"found prior {module}");
            try
            {
                Ag32SoftIpGenerator.Strip(edited, plan.Ips, out _, out _);
                throw new InvalidOperationException($"Edited {module} accepted.");
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP")
            {
                Check(true, $"edited {module} rejected");
            }
        }
        if (unsafePwm)
        {
            try
            {
                await new Ag32NativeBuildService(catalog).RequireImageAsync(copy);
                throw new InvalidOperationException("Old PWM image accepted.");
            }
            catch (StudioXException ex) when (ex.Code == "AG32_SOFT_IP" && ex.Message.Contains("旧版 PWM"))
            {
                Check(true, "old PWM image rejected");
            }
        }
        await planner.ApplyInterconnectAsync(copy, snapshot, plan.Links, ips: plan.Ips);
        var refreshed = await planner.ReadAsync(copy);
        Check(refreshed.Interconnect is { NeedsIpRefresh: false } next && next.Ips.SequenceEqual(plan.Ips) &&
            next.Links.SequenceEqual(plan.Links) && snapshot.Assignments.SequenceEqual(refreshed.Assignments), "upgraded without rewiring");
    }

    internal static async Task RunAsync(string tools, string directory, string archive, string[] options)
    {
        if (options.Any(o => o is not ("--reverse" or "--mixed" or "--min" or "--build")) ||
            options.Count(o => o != "--build") > 1)

        {
            throw new ArgumentException("Use --serial-ip <tools> <new output> <pack> [--reverse | --mixed | --min] [--build]");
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
        var root = Path.Combine(output, "串行互联");
        await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "serial", root, enableAg32Logic: true);
        var snap = await planner.ReadAsync(root);
        Check(snap.Clocks.SysMhz == 200, "default SYSCLK 200 MHz");
        var bank = new Ag32SoftIp("regs", Registers, "AHB", 2, "local");
        var uart = new Ag32SoftIp("line", Uart485, "PAD", 1736, "pads") { LeadTicks = 40, TailTicks = 40 };
        var spi = new Ag32SoftIp("bus", Spi, "PAD", 9, "pads")
        {
            Word = 1,
            LeadTicks = 16,
            TailTicks = 10,
            ActiveTicks = 8,
            IdleTicks = 12
        };
        var edge = new Ag32SoftIp("event1", Edge, "bus.done", 1, "status.0");
        var pwm = new Ag32SoftIp("drive", Pwm, "line.fault", 5000, "pads") { Center = true, DeadTicks = 20 };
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
            throw new InvalidOperationException("Invalid serial configuration accepted.");
        }
        Reject(uart);
        Reject(bank, uart, pwm);
        Reject(bank, uart, spi with
        {
            Word = 0
        });
        Reject(bank, uart with
        {
            Parameter = 15
        });
        Reject(bank, uart with
        {
            TailTicks = 2
        });
        Reject(bank, spi with
        {
            ActiveTicks = 3
        });
        Reject(bank, spi with
        {
            Mode = 4
        });
        Reject(bank, spi with
        {
            Parameter = 25
        });
        Reject(bank, spi, edge with
        {
            Source = "regs.1.0"
        });
        Reject(bank, spi with
        {
            Source = "line.tx"
        }, uart with
        {
            Source = "bus.mosi"
        });
        var routed = Ag32PinPlanService.PreviewSoftIp(snap, [], [bank, uart, spi with { Source = "line.tx", Target = "local" }]);
        Check(routed.Verilog.Contains(".miso(sx_ip_line_tx)") && !routed.Verilog.Contains("ip_bus_miso"), "internal routing");
        if (options.Contains("--reverse"))
        {
            uart = uart with
            {
                Parameter = 200,
                Inverted = true,
                Mode = 1,
                LeadTicks = 13,
                TailTicks = 7
            };
            spi = spi with
            {
                Mode = 3,
                Parameter = 17,
                LsbFirst = true,
                Inverted = true,
                ActiveTicks = 11,
                IdleTicks = 7
            };
        }
        if (options.Contains("--min"))
        {
            uart = uart with
            {
                Parameter = 16,
                Mode = 2,
                LeadTicks = 1,
                TailTicks = 3
            };
            spi = spi with
            {
                Mode = 2,
                Parameter = 1,
                ActiveTicks = 4,
                IdleTicks = 4,
                LeadTicks = 4,
                TailTicks = 3
            };
        }
        var mixed = options.Contains("--mixed");
        if (mixed)
        {
            uart = uart with
            {
                Parameter = 20833,
                Mode = 3
            };
            spi = spi with
            {
                Mode = 1,
                Parameter = 24,
                ActiveTicks = 20,
                IdleTicks = 30
            };
            bank = bank with
            {
                Parameter = 4
            };
            pwm = pwm with
            {
                Word = 2
            };
        }
        Ag32SoftIp[] ips = mixed ? [uart, spi, edge, pwm, bank] : [uart, spi, edge, bank];
        var preview = Ag32PinPlanService.PreviewSoftIp(snap, [], ips);
        Check(preview.Header.Contains("SX_line_TryWrite") && preview.Header.Contains("SX_bus_TryStart") &&
            preview.Links.Length == 0, "C driver and dedicated pins");
        await planner.ApplyInterconnectAsync(root, snap, [], ips: ips);
        snap = await planner.ReadAsync(root);
        var pins = new List<Ag32PinAssignment> { new("ip_line_rx", 2, "INPUT"), new("ip_bus_miso", 10, "INPUT") };
        foreach (var name in new[] { "line_tx", "line_de", "bus_mosi", "bus_sck", "bus_cs" })

        {
            pins.Add(new("ip_" + name, 9 + pins.Count, "OUTPUT"));
        }
        if (mixed)
        {
            pins.Add(new("ip_drive_high", 16, "OUTPUT"));
            pins.Add(new("ip_drive_low", 17, "OUTPUT"));
        }
        await planner.ApplyAsync(root, snap, pins, snap.Clocks);
        snap = await planner.ReadAsync(root);
        Check(snap.Assignments.Length == pins.Count && snap.Interconnect!.Ips.SequenceEqual(ips), "pad binding and roundtrip");
        var main = Path.Combine(root, "src/main.c");
        var source = (await File.ReadAllTextAsync(main)).ReplaceLineEndings("\n");
        var sample = source.Replace("int main(void)", """
            volatile uint8_t received, request;
            volatile uint32_t response, errors;

            int main(void)
            """).Replace("    while (1)\n    {\n    }", """
                /* Set request to 1 or 2 only after verifying the board wiring. */
                while (1)
                {
                    uint8_t octet;
                    uint32_t frame;
                    errors |= SX_line_Status() & (SX_line_REJECTED | SX_line_OVERRUN |
                                                 SX_line_FRAMING | SX_line_PARITY);
                    errors |= SX_bus_Status() & SX_bus_REJECTED;
                    if (SX_line_TryRead(&octet)) received = octet;
                    if (SX_bus_TryRead(&frame)) response = frame;
                    if (request == 1u && SX_line_TryWrite(0x55u)) request = 0u;
                    if (request == 2u && SX_bus_TryStart(SX_bus_MASK, 0u)) request = 0u;
                }
            """);
        Check(sample.Contains("SX_bus_TryStart"), "C sample injected");
        await File.WriteAllTextAsync(main, sample);
        var test = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures/serial.v"));
        var parameters = $"localparam BIT_TICKS={uart.Parameter}, FMT={uart.Mode}, PRE={uart.LeadTicks}, POST={uart.TailTicks}, " +
            $"INV={(uart.Inverted ? 1 : 0)}, BITS={spi.Parameter}, MODE={spi.Mode}, LSB={(spi.LsbFirst ? 1 : 0)}, " +
            $"CSINV={(spi.Inverted ? 1 : 0)}, ACTIVE={spi.ActiveTicks}, IDLE={spi.IdleTicks}, " +
            $"SETUP={spi.LeadTicks}, HOLD={spi.TailTicks}, MIXED={(mixed ? 1 : 0)};";
        await File.WriteAllTextAsync(Path.Combine(root, "sim/tb_user_logic.v"), test.Replace("// CONFIG", parameters));
        var engine = new HdlSimulationEngine(catalog);
        var settings = (await engine.ReadSettingsAsync(root)) with
        {
            DurationNanoseconds = uart.Parameter * 500 + 30000,
            WaveformSignals = ["rx", "tx", "de", "cs", "sck", "mosi", "miso", "rd", "dut.sx_ip_line_valid",
                "dut.sx_ip_line_fault", "dut.sx_ip_bus_done", "dut.sx_ip_event1_out"]
        };
        await engine.SaveSettingsAsync(root, settings);
        var simulation = await engine.RunAsync(root, settings);
        Check((await File.ReadAllTextAsync(simulation.LogPath)).Contains("SERIAL_IP_OK"), "serial RTL assertions");
        if (!options.Contains("--build"))
        {
            return;
        }
        var result = await new BuildService(catalog).BuildAsync(root);
        await File.WriteAllTextAsync(Path.Combine(output, "joint.log"), result.Log);
        Check(result.Success && result.Log.Contains("片内逻辑时序") && !result.Log.Contains("无可分析路径"),
            "native joint build with setup and hold reports");
        var report = await File.ReadAllTextAsync(Path.Combine(root, ".build/ag32-logic/latest/coverage.rpt"));
        Check(!report.Contains("Uncovered connection:") && report.Contains("coverage: 100.0%"), "full timing coverage");
        await new Ag32NativeBuildService(catalog).RequireImageAsync(root);
        Check(true, "clock report and image receipt verified offline");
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
