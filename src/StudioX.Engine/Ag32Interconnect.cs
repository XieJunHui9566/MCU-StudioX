namespace StudioX.Engine;

using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>互联意图和实际 VE 分配共同保存在同一个受管块中，手写连线永不接管。</summary>
internal static class Ag32Interconnect
{
    private const string Marker = "#@StudioX:INTERCONNECT";
    private const string Begin = Marker + " 1";
    private const string End = Marker + " END";
    private const string Prefix = "sx_link_";
    internal static bool HasLinks(byte[] bytes) => bytes.AsSpan().IndexOf("#@StudioX:INTERCONNECT"u8) >= 0 || Ag32SoftIpDesign.Present(bytes);
    private static readonly Regex Gpio = new(@"^GPIO[0-9]{1,2}_[0-7]$", RegexOptions.CultureInvariant);
    private static readonly Regex Record = new(@"^# link ([a-zA-Z_][a-zA-Z_0-9]{0,62}) (INPUT|OUTPUT) ([0-9]{1,10}) ([0-9]{1,10}) (GPIO[0-9]{1,2}_[0-7]) ([0-9]{1,3})( SYS_REG)?$");
    private static StudioXException Error(string message) => new("AG32_INTERCONNECT", message);

    private static (string Text, Ag32InterconnectLink[] Links) Split(byte[] bytes)
    {
        var text = new UTF8Encoding(false, true).GetString(bytes);
        var first = text.IndexOf(Marker, StringComparison.Ordinal);
        if (first < 0)
        {
            return (text, []);
        }
        var last = text.IndexOf(End, first, StringComparison.Ordinal);
        if (last < 0 || first > 0 && text[first - 1] is not ('\n' or '\uFEFF'))

        {
            throw Error("片内互联标记损坏，请检查 pins.ve。");
        }
        var finish = last + End.Length;
        if (text.AsSpan(finish).StartsWith("\r\n"))
        {
            finish += 2;
        }
        else if (text.AsSpan(finish).StartsWith("\n"))
        {
            finish++;
        }
        else if (finish != text.Length)
        {
            throw Error("片内互联结束标记后存在未知内容。");
        }
        var rest = text.Remove(first, finish - first);
        var block = text[first..finish].Replace("\r\n", "\n").TrimEnd('\n');
        var links = new List<Ag32InterconnectLink>();
        foreach (var line in block.Split('\n'))
        {
            var m = Record.Match(line);
            if (!m.Success)
            {
                continue;
            }
            if (links.Count >= 80 || !int.TryParse(m.Groups[3].Value, out var left) || !int.TryParse(m.Groups[4].Value, out var right))

            {
                throw Error("片内互联数量或总线下标超出范围。");
            }
            var link = new Ag32InterconnectLink(m.Groups[5].Value, new(m.Groups[1].Value, m.Groups[2].Value, left, right),
                int.Parse(m.Groups[6].Value, System.Globalization.CultureInfo.InvariantCulture))
            {
                RegisterWrite = m.Groups[7].Success
            };
            CheckShape(link);
            links.Add(link);
        }
        if (rest.Contains(Marker, StringComparison.Ordinal) || links.Count == 0 || block != Mapping(links).TrimEnd('\n'))

        {
            throw Error("片内互联块已被手动修改，声明与实际连线不一致。请保留修改并检查 pins.ve。");
        }
        return (rest, links.ToArray());
    }

    private static void CheckShape(Ag32InterconnectLink link)
    {
        var p = link.Port;
        if (!Gpio.IsMatch(link.Gpio) || p.Direction is not ("INPUT" or "OUTPUT") ||
            !Regex.IsMatch(p.Name, @"\A[A-Za-z_][A-Za-z0-9_]{0,62}\z") || p.Name.StartsWith(Prefix, StringComparison.Ordinal) ||
            p.Left < 0 || p.Right < 0 || Math.Abs((long)p.Left - p.Right) >= 8)

        {
            throw Error($"{p.Name} 需要 1–8 位单向端口，名称以英文字母或下划线开头，仅含英文、数字和下划线。");
        }
        if (link.Offset + link.Width > 8)

        {
            throw Error($"{p.Name} 需要连续 {link.Width} 位，{link.Gpio} 起只剩 {8 - link.Offset} 位。请换起始位或查找空位。");
        }
        if (!link.ToLogic && link.Initial != 0)

        {
            throw Error($"{p.Name} 由 FPGA 输出，不能设置 MCU 启动值。");
        }
        if (!link.ToLogic && link.RegisterWrite)

        {
            throw Error($"{p.Name} 是 FPGA 输出，写入寄存仅用于 MCU → FPGA。");
        }
        if (link.Initial < 0 || link.Initial >= 1 << link.Width)

        {
            throw Error($"{p.Name} 的 {link.Width} 位启动值应为 0–{(1 << link.Width) - 1}。");
        }
    }

    internal static string Mapping(IEnumerable<Ag32InterconnectLink> links)
    {
        var block = new StringBuilder();
        foreach (var link in links)
        {
            if (block.Length == 0)
            {
                block.Append(Begin).Append('\n');
            }
            var p = link.Port;
            block.Append($"# link {p.Name} {p.Direction} {p.Left} {p.Right} {link.Gpio} {link.Initial}");
            if (link.RegisterWrite)
            {
                block.Append(" SYS_REG");
            }
            block.Append('\n');
            for (var i = 0; i < link.Width; i++)
            {
                block.Append($"{link.Bit(i)} {link.Net(i)}\n");
            }
        }
        if (block.Length != 0)
        {
            block.Append(End).Append('\n');
        }
        return block.ToString();
    }

    internal static byte[] Replace(byte[] source, Ag32InterconnectLink[] links)
    {
        var (text, existing) = Split(source);
        if (existing.SequenceEqual(links))
        {
            return source;
        }
        var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var content = Mapping(links).Replace("\n", nl);
        if (existing.Length > 0)
        {
            // 受管块前后都可能有手写指令，更新时保持其位置及原有顺序。
            var start = Encoding.UTF8.GetString(source).IndexOf(Marker, StringComparison.Ordinal);
            return Encoding.UTF8.GetBytes(text.Insert(start, content));
        }
        if (text.Length > 0 && !text.EndsWith('\n'))
        {
            text += nl;
        }
        return Encoding.UTF8.GetBytes(text + content);
    }

    internal static Ag32InterconnectPlan Inspect(byte[] source, IReadOnlyList<Ag32PinFunction> functions,
        string[]? system = null, bool canDeclare = false)
    {
        var (text, links) = Split(source);
        var shared = functions.Where(f => !f.IsVerilog && f.SharedGpio is not null).ToDictionary(f => f.Name, f => f.SharedGpio!);
        var used = new Dictionary<string, string>(StringComparer.Ordinal);
        var manual = new List<Ag32InternalWire>();
        var bound = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in text.TrimStart('\uFEFF').Split('\n'))
        {
            var fields = raw.Split('#')[0].Split([' ', '\t', ':', '\r'], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2)
            {
                continue;
            }
            var (name, signal) = (fields[0], fields[1]);
            if (links.Length != 0 && (signal.StartsWith(Prefix, StringComparison.Ordinal) || name.StartsWith(Prefix, StringComparison.Ordinal)))

            {
                throw Error("检测到独立的 sx_link_ 连线，请检查片内互联块是否完整。");
            }
            if (signal.StartsWith("PIN_", StringComparison.Ordinal))
            {
                continue;
            }
            if (!shared.TryGetValue(name, out var gpio) && !Gpio.IsMatch(name))
            {
                continue;
            }
            used[gpio ?? name] = name + " ↔ " + signal;
            manual.Add(new(gpio ?? name, name, signal));
            foreach (var suffix in new[] { "", "_in", "_out_data", "_out_en" })
            {
                bound.Add(signal.Split('[')[0] + suffix);
            }
        }
        var reserved = Ag32Setup.Read(source).Units.Keys
            .Where(k => k == "HyperRAM" || k.StartsWith("LOCAL_INT", StringComparison.Ordinal)).ToArray();
        return new(links, used, manual.ToArray(), system ?? [], bound.ToArray(), canDeclare)
        {
            Ips = Ag32SoftIpDesign.Read(source, reserved),
            ReservedUnits = reserved
        };
    }

    internal static void Validate(Ag32InterconnectPlan plan, IReadOnlyList<Ag32InterconnectLink> links,
        IReadOnlyList<Ag32PinFunction> functions, IReadOnlyList<Ag32PinAssignment> pins, IReadOnlyList<Ag32VerilogPort>? ports)
    {
        Ag32SoftIpDesign.CheckConnections(plan.Ips, links, ports, pins);
        if (links.Count == 0)
        {
            return;
        }
        var known = functions.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var used = new Dictionary<string, string>(plan.Occupied, StringComparer.Ordinal);
        var taken = new HashSet<string>(plan.BoundPorts, StringComparer.Ordinal);
        foreach (var pin in pins)
        {
            if (known.GetValueOrDefault(pin.Function)?.SharedGpio is { } gpio)

            {
                used[gpio] = $"{pin.Function} / PIN_{pin.PinNumber}";
            }
            if (pin.Name is { Length: > 0 } symbol && links.Any(l => l.Function == symbol))

            {
                throw Error($"生成函数 {symbol} 与 PIN_{pin.PinNumber} 的引脚名冲突。");
            }
            taken.Add(pin.Function.Split('[')[0]);
        }
        if (ports?.Any(port => port.Name.StartsWith(Prefix, StringComparison.Ordinal)) == true)

        {
            throw Error("顶层端口不能占用片内互联的 sx_link_ 前缀。");
        }
        foreach (var link in links)
        {
            CheckShape(link);
            var name = link.Port.Name;
            if (!taken.Add(name))
            {
                throw Error($"端口 {name} 已在其它连线或封装脚上使用。");
            }
            if (ports is not null && !ports.Contains(link.Port))

            {
                throw Error($"端口 {name} 不存在或方向、位宽、下标已变化。请重新连接。");
            }
            for (var i = 0; i < link.Width; i++)
            {
                var bit = link.Bit(i);
                if (!known.TryGetValue(bit, out var function) || function.SharedGpio != bit || function.IsVerilog)

                {
                    throw Error($"当前型号不提供 {bit}。");
                }
                if (!used.TryAdd(bit, name))
                {
                    throw Error($"{bit} 已用于 {used[bit]}，不能再连接 {name}。");
                }
            }
        }
    }
}
