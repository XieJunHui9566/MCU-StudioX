using StudioX.Engine.Hdl;
using StudioX.Foundation;

internal static class ConstrainedGuardChecks
{
    internal static void Run()
    {
        const string vex = "serial_sample PIN_2\r\nobserved      PIN_21\r\nPIN_HSE       PIN_HSE\r\n";
        const string input = "set_max_delay -from [get_ports {serial_sample}] 5";
        const string output = "set_min_delay -to [get_ports {observed}] 0.25";
        if (!Ag32ConstraintGuard.PortDelaysOnly($"# Input and output\r\n{input}\r\n\r\n{output}\r\n", vex) ||
            !Ag32ConstraintGuard.PortDelaysOnly(input.Replace("{serial_sample}", "serial_sample"), vex))

        {
            throw new InvalidDataException("Simple pin delays were rejected.");
        }
        foreach (var rejected in new[]
        {
            input.Replace("serial_sample", "missing"), input.Replace("serial_sample", "serial_*"),
            input.Replace("serial_sample", "serial_sample observed"), input.Replace("get_ports", "get_pins"),
            input.Replace("{serial_sample}", "serial_sample}"), input.Replace("{serial_sample}", "{serial_sample"),
            input.Replace("{serial_sample}", "$serial_sample"), input.Replace("{serial_sample}", "serial_*"),
            input.Replace("-from", "-through"),
            input.Replace("] 5", "] 0"), input.Replace("] 5", "] -1"), input.Replace("] 5", "] $period"),
            input + " # trailing", input + "; set_false_path -to [all_registers]",
            "set_max_delay -from \\\n[get_ports {serial_sample}] 5", "create_clock -period 5 [get_ports {observed}]"
        })

        {
            if (Ag32ConstraintGuard.PortDelaysOnly(output + "\n" + rejected, vex))

            {
                throw new InvalidDataException("Unsupported SDC allowed remapping: " + rejected);
            }
        }

        // 保留原生 VQM 的转义标识符和端口格式，允许组合逻辑替换 D 端数据源。
        const string vqm = """
            module pins(observed, serial_sample);
              output observed;
              wire observed;
              input serial_sample;
              wire serial_sample;
              dffeas \macro_inst|observed_reg  (
                .aload(1'h0),
                .asdata(1'h1),
                .clk(\macro_inst|sys_clock ),
                .clrn(sys_resetn),
                .d(\macro_inst|result_bit ),
                .ena(1'h1),
                .prn(1'h1),
                .q(\macro_inst|observed_reg_q ),
                .sclr(1'h0),
                .sload(1'h0)
              );
            endmodule
            """;
        var remapped = vqm.Replace("result_bit", "new_data");
        if (!Ag32ConstraintGuard.SameBoundaries(vqm, remapped))

        {
            throw new InvalidDataException("Equivalent register boundaries were rejected.");
        }
        foreach (var (before, after) in new[]
        {
            ("input serial_sample;", "input other;"), ("output observed;", "input observed;"),
            ("observed_reg  (", "other_reg  ("), ("sys_clock", "bus_clock"), ("sys_resetn", "other_resetn"),
            (".prn(1'h1)", ".prn(1'h0)"), ("observed_reg_q", "other_q"), ("dffeas", "other_cell")
        })

        {
            if (Ag32ConstraintGuard.SameBoundaries(vqm, remapped.Replace(before, after)))

            {
                throw new InvalidDataException("Changed VQM boundary was accepted: " + before);
            }
        }
        // 布线后到达时间和所需时间可变，原约束的起止点、时钟方向和预算必须保留。
        const string pad = "Setup   0.108, macro_inst|sx_ip_u_bus|cs_reg to ip_bus_cs, clock PIN_HSI to n/a 9.000, Arr   8.892, Req   9.000";
        const string enable = "Setup   1.282, macro_inst|sx_ip_u_regs|selected_reg to clken_ctrl_X10011_Y10001_N1, clock pll_inst|clkout0 5.000, Arr   4.243, Req   5.525";
        static HashSet<string> Paths(bool portOnly, params string[] lines) =>
            Ag32ConstraintGuard.Budgets(lines, "Setup", portOnly);
        var changed = pad.Replace("0.108", "-0.051").Replace("Arr   8.892, Req   9.000", "Arr   9.172, Req   9.121");
        var moved = enable.Replace("X10011_Y10001_N1", "X10004_Y10002_N3");
        foreach (var portOnly in new[] { false, true })
        {
            var paths = Paths(portOnly, pad, enable);
            if (!paths.SetEquals(Paths(portOnly, enable, changed)) ||
                paths.SetEquals(Paths(portOnly, pad, moved)) != portOnly ||
                paths.SetEquals(Paths(portOnly, pad)))

            {
                throw new InvalidDataException("Incorrect timing path comparison or clock-enable normalization.");
            }
            foreach (var altered in new[] { pad.Replace("cs_reg", "sck_reg"), pad.Replace("ip_bus_cs", "ip_bus_sck"),
                pad.Replace("PIN_HSI", "PIN_HSE"), pad.Replace("PIN_HSI to n/a", "n/a to PIN_HSI"),
                pad.Replace("n/a 9.000", "n/a 10.000") })

            {
                if (paths.SetEquals(Paths(portOnly, altered, enable)))

                {
                    throw new InvalidDataException("Changed path or timing budget was accepted: " + altered);
                }
            }
        }
        foreach (string[] invalid in new[] { new[] { "Coverage report" }, new[] { pad, "Setup   unknown path format" } })
        {
            try
            {
                Paths(true, invalid);
                throw new InvalidDataException("Incomplete timing path report was accepted.");
            }
            catch (StudioXException ex) when (ex.Code == "AG32_LOGIC_TIMING")
            {
            }
        }
        Console.WriteLine("PASS AG32 port delays, VQM register boundaries and timing path budgets");
    }
}
