namespace StudioX.Engine;

using System.Text;
using System.Text.RegularExpressions;
using static Ag32SoftIpDesign;

/// <summary>把已验证的具名端口、寄存器和位宽映射到共享的 GPIO 与 AHB 生成器。</summary>
internal static class Ag32MultiIp
{
    private static string Net(Ag32SoftIp ip, string field) => ip.Wire + "_" + field;
    private static string ReadNet(Ag32SoftIp ip, string field) => Net(ip, field) + "_result";

    internal static string Signal(string source, int width)
    {
        var parts = source.Split('.');
        if (parts.Length == 2)
        {
            return $"sx_ip_{parts[0]}_{parts[1]}";
        }
        var bit = int.Parse(parts[1]) * 32 + int.Parse(parts[2]);
        return $"sx_ip_{parts[0]}_words[{bit}{(width == 1 ? "" : "+:" + width)}]";
    }

    internal static void ValidateRoutes(Ag32SoftIp ip, HashSet<string> bits)
    {
        var config = ip.Settings!;
        var layout = ip.Package!.Layout!;
        for (var i = 0; i < layout.Inputs.Length; i++)

        {
            if (config.Sources[i] == "MCU" && layout.Width(layout.Inputs[i].Width, config) > 8)

            {
                throw Error($"{ip.Name}.{layout.Inputs[i].Name} 超过一组 GPIO 的 8 位，请改接寄存器或同宽端口。");
            }
        }
        for (var i = 0; i < layout.Outputs.Length; i++)
        {
            var output = layout.Outputs[i];
            var target = config.Targets[i];
            var width = layout.Width(output.Width, config);
            if (target == "local" || target == "gpio" && width <= 8)
            {
                continue;
            }
            if (target == "pads")
            {
                if (layout.FormatVersion != 3 || width > 8)

                {
                    throw Error($"{ip.Name}.{output.Name} 的封装脚输出需要格式 3 和 1–8 位端口。");
                }
                continue;
            }
            if (!Regex.IsMatch(target, @"\Astatus\.(?:[0-9]|[12][0-9]|3[01])\z") ||
                int.Parse(target.AsSpan(7)) + width > 32)

            {
                throw Error($"{ip.Name}.{output.Name} 的 {width} 位输出超出范围。GPIO 最多 8 位，状态共 32 位。");
            }
        }
        foreach (var (bit, signal) in ip.StatusBits())

        {
            if (!bits.Add("status." + bit))
            {
                throw Error($"{signal} 的状态位 {bit} 已被占用。");
            }
        }
    }

    internal static IEnumerable<Ag32VerilogPort> Ports(Ag32SoftIp ip)
    {
        var config = ip.Settings!;
        var layout = ip.Package!.Layout!;
        for (var i = 0; i < layout.Inputs.Length; i++)

        {
            if (config.Sources[i] == "MCU")
            {
                yield return Pin(layout.Inputs[i], "INPUT");
            }
        }
        for (var i = 0; i < layout.Outputs.Length; i++)

        {
            if (config.Targets[i] == "gpio")
            {
                yield return Pin(layout.Outputs[i], "OUTPUT");
            }
        }
        foreach (var pad in PadOutputs(ip))
        {
            yield return pad.Port;
        }
        Ag32VerilogPort Pin(Ag32IpPort port, string direction) =>
            new(ip.Pin(port.Name), direction, layout.Width(port.Width, config) - 1, 0);
    }

    // 每位对应一个独立物理脚。单比特也带下标，改变位宽时已绑定的位号保持稳定。
    internal static IEnumerable<(Ag32VerilogPort Port, string Signal)> PadOutputs(Ag32SoftIp ip)
    {
        var config = ip.Settings!;
        var layout = ip.Package!.Layout!;
        for (int i = 0; i < layout.Outputs.Length; i++)
        {
            if (config.Targets[i] != "pads")
            {
                continue;
            }
            var output = layout.Outputs[i];
            var width = layout.Width(output.Width, config);
            for (int bit = 0; bit < width; bit++)

            {
                yield return (new(ip.Pin($"{output.Name}_pad{bit}"), "OUTPUT", 0, 0),
                                    Net(ip, output.Name) + (width == 1 ? "" : $"[{bit}]"));
            }
        }
    }

    internal static IEnumerable<(string Name, int Width)> Nets(Ag32SoftIp ip)
    {
        var layout = ip.Package!.Layout!;
        foreach (var p in layout.Outputs)
        {
            yield return (Net(ip, p.Name), layout.Width(p.Width, ip.Settings!));
        }
        foreach (var reg in layout.Registers)

        {
            if (reg.Access != Ag32AhbAccess.WO)
            {
                yield return (ReadNet(ip, reg.Name), layout.Width(reg.Width, ip.Settings!));
            }
        }
    }

    internal static string Response(Ag32SoftIp ip, int slot)
    {
        if (ip.Settings is not { } config)
        {
            return ip.Wire + "_result";
        }
        var layout = ip.Package!.Layout!;
        var reg = layout.Registers[config.Words.IndexOf(slot)];
        if (reg.Access == Ag32AhbAccess.WO)
        {
            return "32'b0";
        }
        var name = ReadNet(ip, reg.Name);
        var width = layout.Width(reg.Width, config);
        return width == 32 ? name : $"{{{32 - width}'b0, {name}}}";
    }

    internal static void Instantiate(StringBuilder body, Ag32SoftIp ip, Ag32SoftIp? bank, string clock)
    {
        var config = ip.Settings!;
        var layout = ip.Package!.Layout!;
        var args = layout.Parameters.Select((p, i) => $".{p.Name}({config.Values[i]})");
        var overrides = layout.Parameters.Length == 0 ? "" : $" #({string.Join(", ", args)})";
        body.AppendLine($"    {ip.Package.Module}{overrides} sx_ip_u_{ip.Name} (");
        var pins = new List<string> { clock };
        for (var i = 0; i < layout.Inputs.Length; i++)
        {
            var input = layout.Inputs[i];
            var width = layout.Width(input.Width, config);
            var signal = config.Sources[i] switch
            {
                "MCU" => ip.Pin(input.Name),
                "zero" => $"{width}'b0",
                var s => Signal(s, width)
            };
            pins.Add($".{input.Name}({signal})");
        }
        foreach (var output in layout.Outputs)
        {
            pins.Add($".{output.Name}({Net(ip, output.Name)})");
        }
        for (var i = 0; i < layout.Registers.Length; i++)
        {
            var reg = layout.Registers[i];
            var slot = config.Words[i];
            if (reg.Access != Ag32AhbAccess.RO)
            {
                pins.Add($".{reg.Name}_control({bank!.Wire}_words[{32 * slot}+:{layout.Width(reg.Width, config)}])");
                pins.Add($".{reg.Name}_post({bank.Wire}_posted[{slot}])");
            }
            if (reg.Access != Ag32AhbAccess.WO)
            {
                pins.Add($".{reg.Name}_result({ReadNet(ip, reg.Name)})");
            }
        }
        body.AppendLine("        " + string.Join(",\n        ", pins) + ");");
        for (var i = 0; i < layout.Outputs.Length; i++)
        {
            var output = layout.Outputs[i];
            if (config.Targets[i] == "gpio")
            {
                body.AppendLine($"    assign {ip.Pin(output.Name)} = {Net(ip, output.Name)};");
            }
        }
        foreach (var (port, signal) in PadOutputs(ip))

        {
            body.AppendLine($"    assign {port.Name} = {signal};");
        }
    }

    internal static void Describe(StringBuilder text, Ag32SoftIp ip)
    {
        var layout = ip.Package!.Layout!;
        var config = ip.Settings!;
        text.AppendLine($"{ip.Name} · {layout.Title} · {layout.Id} v{layout.Version} · sys_clock / resetn");
        for (var i = 0; i < layout.Parameters.Length; i++)

        {
            text.AppendLine($"  {layout.Parameters[i].Name} = {config.Values[i]}");
        }
        for (var i = 0; i < layout.Inputs.Length; i++)

        {
            text.AppendLine($"  {config.Sources[i]} → {layout.Inputs[i].Name} [{layout.Width(layout.Inputs[i].Width, config)}]");
        }
        for (var i = 0; i < layout.Outputs.Length; i++)

        {
            text.AppendLine($"  {ip.Name}.{layout.Outputs[i].Name} [{layout.Width(layout.Outputs[i].Width, config)}] → {config.Targets[i]}");
        }
        for (var i = 0; i < layout.Registers.Length; i++)
        {
            var reg = layout.Registers[i];
            text.AppendLine($"  AHB word {config.Words[i]} · {reg.Name} · {reg.Access} [{layout.Width(reg.Width, config)}]");
        }
    }

    internal static void Driver(StringBuilder code, Ag32SoftIp ip, Ag32SoftIp? bank)
    {
        var layout = ip.Package!.Layout!;
        var config = ip.Settings!;
        var n = "SX_" + ip.Name;
        var b = "SX_" + bank?.Name;
        for (var i = 0; i < layout.Parameters.Length; i++)

        {
            code.AppendLine($"#define {n}_PARAM_{layout.Parameters[i].Name} {config.Values[i]}u");
        }
        for (var i = 0; i < layout.Inputs.Length; i++)
        {
            var p = layout.Inputs[i];
            code.AppendLine($"#define {n}_WIDTH_{p.Name} {layout.Width(p.Width, config)}u");
            if (config.Sources[i] == "MCU")

            {
                code.AppendLine($"static inline void {n}_Drive_{p.Name}(uint8_t value) {{ FPGA_{ip.Pin(p.Name)}_Write(value); }}");
            }
        }
        for (var i = 0; i < layout.Outputs.Length; i++)
        {
            var p = layout.Outputs[i];
            var width = layout.Width(p.Width, config);
            code.AppendLine($"#define {n}_WIDTH_{p.Name} {width}u");
            var target = config.Targets[i];
            if (target is "local" or "pads")
            {
                continue;
            }
            var read = target == "gpio" ? $"FPGA_{ip.Pin(p.Name)}_Read()" :
                $"({b}_Status() >> {target[7..]}) & 0x{uint.MaxValue >> (32 - width):X8}u";
            code.AppendLine($"static inline uint32_t {n}_Sample_{p.Name}(void) {{ return {read}; }}");
        }
        for (var i = 0; i < layout.Registers.Length; i++)
        {
            var reg = layout.Registers[i];
            var slot = config.Words[i];
            var width = layout.Width(reg.Width, config);
            code.AppendLine($"#define {n}_WIDTH_{reg.Name} {width}u");
            code.AppendLine($"#define {n}_WORD_{reg.Name} {slot}u");
            code.AppendLine($"#define {n}_OFFSET_{reg.Name} 0x{bank!.Map?[slot].Offset ?? Ag32AhbMap.DefaultOffset(slot):X2}u");
            if (reg.Access != Ag32AhbAccess.RO)
            {
                var guard = width == 32 ? "" : $"value <= 0x{uint.MaxValue >> (32 - width):X8}u && ";
                code.AppendLine($"static inline int {n}_Write_{reg.Name}(uint32_t value) {{ return {guard}{b}_Write({slot}u, value); }}");
            }
            if (reg.Access != Ag32AhbAccess.WO)

            {
                code.AppendLine($"static inline int {n}_Read_{reg.Name}(uint32_t *value) {{ return {b}_Read({slot}u, value); }}");
            }
        }
    }
}
