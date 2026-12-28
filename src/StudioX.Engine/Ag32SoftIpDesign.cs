namespace StudioX.Engine;

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using StudioX.Foundation;
using static Ag32SoftIpKind;

internal static class Ag32SoftIpDesign
{
    private const string Marker = "#@StudioX:SOFT_IP";
    internal static bool Present(byte[] bytes) => bytes.AsSpan().IndexOf("#@StudioX:SOFT_IP"u8) >= 0;
    internal static StudioXException Error(string message) => new("AG32_SOFT_IP", message);
    private static string Pack<T>(T value) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value, Ag32IpPackage.Json));
    private static T Unpack<T>(string value) where T : class
    {
        if (value.Length > 300000)
        {
            throw Error("轻量 IP 配置过大。");
        }
        try
        {
            return JsonSerializer.Deserialize<T>(Convert.FromBase64String(value), Ag32IpPackage.Json)
                ?? throw Error("轻量 IP 配置不能为空。");
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw Error("轻量 IP 映射或封装快照损坏。" + ex.Message);
        }
    }
    private static string Line(Ag32SoftIp ip)
    {
        var common = $"{ip.Name} {ip.Kind} {ip.Source} {ip.Parameter} {ip.Target}";
        return ip.Kind switch
        {
            Registers when ip.LogicOnly => $"{Marker} 9 {common} logic{(ip.Map == null ? "" : " " + Pack(ip.Map))}",
            Registers when ip.Map != null => $"{Marker} 6 {common} {Pack(ip.Map)}",
            Open when ip.Settings != null => $"{Marker} 8 {common} {Pack(ip.Package)} {Pack(ip.Settings)}",
            Open => $"{Marker} 7 {common} {ip.Word} {Pack(ip.Package)}",
            Ag32SoftIpKind.Encoder => $"{Marker} 2 {common} {ip.Channels} {ip.Divider}",
            Pwm => $"{Marker} 2 {common} {ip.Word} {ip.DeadTicks} {(ip.Center ? 1 : 0)}",
            OneWire when ip.StrongPullup => $"{Marker} 5 {common} {ip.Word} {ip.Mode} SPU",
            OneWire => $"{Marker} 4 {common} {ip.Word} {ip.Mode}",
            Uart485 or Spi => $"{Marker} 3 {common} {ip.Word} {ip.Mode} {ip.LeadTicks} {ip.TailTicks} {(ip.Inverted ? 1 : 0)} {ip.ActiveTicks} {ip.IdleTicks} {(ip.LsbFirst ? 1 : 0)}",
            _ => $"{Marker} 1 {common}"
        };
    }

    internal static Ag32SoftIp[] Read(byte[] source, string[]? reservedUnits = null)
    {
        if (!Present(source))
        {
            return [];
        }
        var list = new List<Ag32SoftIp>();
        foreach (var line in Encoding.UTF8.GetString(source).TrimStart('\uFEFF').Split('\n')
                     .Where(l => l.Contains(Marker, StringComparison.Ordinal)).Select(l => l.TrimEnd('\r')))
        {
            var p = line.Split(' ');
            if (p.Length < 7 || !Enum.TryParse<Ag32SoftIpKind>(p[3], out var kind) || !int.TryParse(p[5], out var value) ||
                list.Count >= Ag32SoftIp.MaxInstances)

            {
                throw Error("pins.ve 中的轻量 IP 配置不完整或版本不受支持。");
            }
            var ip = new Ag32SoftIp(p[2], kind, p[4], value, p[6]);
            if (kind == Registers && p.Length is 8 or 9 && p[1] == "9" && p[7] == "logic")

            {
                ip = ip with
                {
                    LogicOnly = true,
                    Map = p.Length == 9 ? Unpack<Ag32AhbMap>(p[8]) : null
                };
            }
            else if (kind == Registers && p is [_, "6", _, _, _, _, _, var map])

            {
                ip = ip with
                {
                    Map = Unpack<Ag32AhbMap>(map)
                };
            }
            else if (kind == Open && p is [_, "8", _, _, _, _, _, var package, var settings])

            {
                ip = ip with
                {
                    Package = Unpack<Ag32IpPackage>(package),
                    Settings = Unpack<Ag32IpSettings>(settings)
                };
            }
            else if (kind == Open && p.Length == 9 && int.TryParse(p[7], out var slot))

            {
                ip = ip with
                {
                    Package = Unpack<Ag32IpPackage>(p[8]),
                    Word = slot
                };
            }
            else if (kind == OneWire)
            {
                if (p.Length is not (9 or 10) || !int.TryParse(p[7], out var word) || !int.TryParse(p[8], out var sample))

                {
                    throw Error("1-Wire 参数缺失，请检查 pins.ve。");
                }
                ip = ip with
                {
                    Word = word,
                    Mode = sample,
                    StrongPullup = p.Length == 10
                };
            }
            else if (ip.IsSerial)
            {
                if (p.Length != 15 || !int.TryParse(p[7], out var word) || !int.TryParse(p[8], out var mode) ||
                    !int.TryParse(p[9], out var lead) || !int.TryParse(p[10], out var tail) ||
                    !int.TryParse(p[12], out var active) || !int.TryParse(p[13], out var idle))

                {
                    throw Error("串行 IP 参数缺失，请检查 pins.ve。");
                }
                ip = ip with
                {
                    Word = word,
                    Mode = mode,
                    LeadTicks = lead,
                    TailTicks = tail,
                    Inverted = p[11] == "1",
                    ActiveTicks = active,
                    IdleTicks = idle,
                    LsbFirst = p[14] == "1"
                };
            }
            else if (p.Length >= 9 && int.TryParse(p[7], out var first) && int.TryParse(p[8], out var second))

            {
                ip = kind == Ag32SoftIpKind.Encoder ? ip with
                {
                    Channels = first,
                    Divider = second
                } :
                                    ip with
                                    {
                                        Word = first,
                                        DeadTicks = second,
                                        Center = p.Length == 10 && p[9] == "1"
                                    };
            }
            if (line != Line(ip))
            {
                throw Error("pins.ve 中的轻量 IP 参数无效，请检查版本和字段。");
            }
            list.Add(ip);
        }
        var ips = list.ToArray();
        Validate(ips);
        if (ips.Any(p => p.Kind == Registers))
        {
            Ag32AhbMap.CheckRouting(ips, reservedUnits ?? Ag32Setup.Read(source).Units.Keys.ToArray());
        }
        return ips;
    }

    internal static byte[] Replace(byte[] bytes, Ag32SoftIp[] ips)
    {
        if (Read(bytes).SequenceEqual(ips))
        {
            return bytes;
        }
        var text = Encoding.UTF8.GetString(bytes);
        var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        text = Regex.Replace(text, @"(?m)(?<=^|\uFEFF)#@StudioX:SOFT_IP[^\n]*\n?", "");
        if (text.Length != 0 && !text.EndsWith('\n'))
        {
            text += nl;
        }
        return Encoding.UTF8.GetBytes(text + string.Concat(ips.Select(ip => Line(ip) + nl)));
    }

    internal static IEnumerable<Ag32VerilogPort> Ports(Ag32SoftIp[] ips, bool padsOnly = false)
    {
        foreach (var ip in ips)
        {
            if (padsOnly && !ip.UsesPads)
            {
                continue;
            }
            if (ip.Settings != null)
            {
                var ports = padsOnly ? Ag32MultiIp.PadOutputs(ip).Select(p => p.Port) : Ag32MultiIp.Ports(ip);
                foreach (var port in ports)
                {
                    yield return port;
                }
                continue;
            }
            if (ip.Kind == OneWire)
            {
                yield return new(ip.Pin("dq"), "INOUT", 0, 0);
                if (ip.StrongPullup)
                {
                    yield return new(ip.Pin("spu"), "OUTPUT", 0, 0);
                }
                continue;
            }
            if (ip.IsSerial)
            {
                if (ip.Source == "PAD")
                {
                    yield return new(ip.Pin(Ag32SerialIp.Input(ip)), "INPUT", 0, 0);
                }
                if (ip.Target == "pads")

                {
                    foreach (var pin in Ag32SerialIp.Pads(ip))
                    {
                        yield return new(ip.Pin(pin), "OUTPUT", 0, 0);
                    }
                }
                continue;
            }
            if (ip.Kind == Ag32SoftIpKind.Encoder)
            {
                for (var i = 0; i < ip.Channels; i++)
                {
                    if (ip.Source == "MCU")
                    {
                        yield return new(ip.Pin($"ab{i}"), "INPUT", 1, 0);
                    }
                    else
                    {
                        yield return new(ip.Pin($"a{i}"), "INPUT", 0, 0);
                        yield return new(ip.Pin($"b{i}"), "INPUT", 0, 0);
                    }
                }
                continue;
            }
            if (ip.Kind == Pwm && ip.Target == "pads")
            {
                yield return new(ip.Pin("high"), "OUTPUT", 0, 0);
                yield return new(ip.Pin("low"), "OUTPUT", 0, 0);
            }
            if (ip.Source is "MCU" or "PAD")
            {
                yield return new(ip.Input, "INPUT", 0, 0);
            }
            if (padsOnly || ip.Target != "gpio")
            {
                continue;
            }
            yield return new(ip.Output, "OUTPUT", 0, 0);
            if (ip.Kind == Edge)
            {
                yield return new(ip.Ack, "INPUT", 0, 0);
            }
        }
    }

    internal static IEnumerable<string> Outputs(Ag32SoftIp ip)
    {
        if (ip.IsSerial)
        {
            if (ip.Kind == OneWire)
            {
                foreach (var pin in new[] { "level", "present", "drive_low" })
                {
                    yield return $"{ip.Name}.{pin}";
                }
                if (ip.StrongPullup)
                {
                    yield return $"{ip.Name}.spu";
                }
            }
            else
            {
                foreach (var pin in Ag32SerialIp.Pads(ip))
                {
                    yield return $"{ip.Name}.{pin}";
                }
            }
            foreach (var pin in new[] { "busy", "valid", "fault", "done" })
            {
                yield return $"{ip.Name}.{pin}";
            }
        }
        else if (ip.Kind == Ag32SoftIpKind.Encoder)
        {
            for (var i = 0; i < Math.Min(4, ip.Channels); i++)

            {
                foreach (var pin in new[] { "step", "reverse", "error" })
                {
                    yield return $"{ip.Name}.{pin}{i}";
                }
            }
        }
        else if (ip.Kind == Pwm)
        {
            foreach (var pin in new[] { "high", "low", "cycle", "fault" })
            {
                yield return $"{ip.Name}.{pin}";
            }
        }
        else if (ip.Package?.Layout is { } layout)
        {
            foreach (var output in layout.Outputs)
            {
                var name = ip.Name + "." + output.Name;
                yield return name;
                var width = Math.Clamp(ip.SignalWidth(name), 1, 32);
                if (width > 1)

                {
                    for (var bit = 0; bit < width; bit++)
                    {
                        yield return $"{name}[{bit}]";
                    }
                }
            }
        }
        else if (ip.Kind == Registers)
        {
            for (var word = 0; word < Math.Min(ip.Parameter, Ag32AhbMap.MaxWords); word++)

            {
                for (var bit = 0; bit < 32; bit++)
                {
                    yield return $"{ip.Name}.{word}.{bit}";
                }
            }
        }
        else
        {
            yield return ip.Name + ".out";
            if (ip.Kind == Edge)
            {
                yield return ip.Name + ".pulse";
            }
        }
    }

    internal static void Validate(Ag32SoftIp[] ips)
    {
        if (ips.Length > Ag32SoftIp.MaxInstances)
        {
            throw Error($"每个设计最多支持 {Ag32SoftIp.MaxInstances} 个轻量 IP 实例。");
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bits = new HashSet<string>();
        var sources = new Dictionary<string, Ag32SoftIp>();
        Ag32SoftIp? bank = null;
        var words = new Dictionary<int, Ag32SoftIp>();
        var encoder = false;
        var packages = new Dictionary<string, Ag32IpPackage>();
        foreach (var ip in ips)
        {
            if (ip.Kind != Registers && (ip.Map != null || ip.LogicOnly) || (ip.Kind == Open) != (ip.Package != null))

            {
                throw Error("寄存器映射或开放 IP 封装与模块类型不一致。");
            }
            if (ip.Kind != Open)
            {
                Ag32BuiltInIp.ValidateInstance(ip);
            }
            if (ip.Package != null)
            {
                ip.Package.Validate();
                if (packages.TryGetValue(ip.Package.Descriptor.Id, out var prior) && prior != ip.Package)

                {
                    throw Error($"工程内 {ip.Package.Descriptor.Id} 存在多个不同的封装版本。");
                }
                packages[ip.Package.Descriptor.Id] = ip.Package;
            }
            if ((ip.Settings != null) != (ip.Package?.Layout != null))

            {
                throw Error("缺少多端口实例配置或配置与清单不符。");
            }
            if (ip.Settings != null)
            {
                ip.Settings.Validate(ip.Package!.Layout!);
                if (ip.Source != "ports" || ip.Parameter != 0 || ip.Target != "local" || ip.Word != 0)

                {
                    throw Error("多端口模块应通过具名端口和寄存器接线。");
                }
            }
            if (!Regex.IsMatch(ip.Name, @"\A[A-Za-z][A-Za-z0-9_]{0,30}\z") || !names.Add(ip.Name) || ip.Name is "port" or "MCU" or "PAD")

            {
                throw Error($"实例名 {ip.Name} 重复或无效。使用英文字母开头，最多 31 个字母、数字和下划线。");
            }
            if (ip.Kind != Ag32SoftIpKind.Encoder && (ip.Channels != 1 || ip.Divider != 1) ||
                !ip.OwnsWord && ip.Word != 0 || ip.Kind != Pwm && (ip.Center || ip.DeadTicks != 0) ||
                !ip.IsSerial && (ip.Mode != 0 || ip.LeadTicks != 0 || ip.TailTicks != 0 || ip.Inverted) ||
                ip.Kind != Spi && (ip.ActiveTicks != 0 || ip.IdleTicks != 0 || ip.LsbFirst) ||
                ip.Kind != OneWire && ip.StrongPullup)

            {
                throw Error($"{ip.Name} 携带了其他类型模块的参数，请重新设置。");
            }
            foreach (var slot in ip.WordIndices)

            {
                if (slot is < 0 or >= Ag32AhbMap.MaxWords || !words.TryAdd(slot, ip))

                {
                    throw Error($"{ip.Name} 需要独占有效的 AHB 寄存器，字 {slot} 重复或超出范围。");
                }
            }
            switch (ip.Kind)
            {
                case Open when ip.Settings != null:
                    Ag32MultiIp.ValidateRoutes(ip, bits);
                    break;
                case Open:
                    var d = ip.Package!.Descriptor;
                    if (ip.Parameter < d.Minimum || ip.Parameter > d.Maximum)

                    {
                        throw Error($"{ip.Name} 的{d.Parameter}范围为 {d.Minimum}–{d.Maximum}。");
                    }
                    break;
                case OneWire:
                    if (ip.Source != "PAD" || ip.Target != "pads" || ip.Parameter is < 8 or > 255 ||
                        ip.Mode is < 12 or > 14 || ip.LeadTicks != 0 || ip.TailTicks != 0 || ip.Inverted)

                    {
                        throw Error($"{ip.Name} 需要双向 DQ、8–255 MHz 整数系统时钟及 12–14 µs 采样点。");
                    }
                    break;
                case Uart485 or Spi:
                    Ag32SerialIp.Validate(ip);
                    break;
                case Ag32SoftIpKind.Encoder:
                    if (encoder)
                    {
                        throw Error("每个设计使用一个正交编码器组，可选 1–4 路。");
                    }
                    if (ip.Channels is < 1 or > 4 || ip.Parameter is < 2 or > 256 || ip.Divider is not (1 or 16 or 256 or 4096)
                        || ip.Source is not ("PAD" or "MCU") || ip.Target != "position")

                    {
                        throw Error($"{ip.Name} 需要 1–4 路 A/B 输入、2–256 次稳定采样及有效采样分频。");
                    }
                    encoder = true;
                    break;
                case Pwm:
                    if (ip.Parameter is < 8 or > 65535 || ip.DeadTicks is < 0 or > 255 || ip.DeadTicks >= ip.Parameter ||
                        ip.Target is not ("pads" or "local") || ip.Source is "MCU" or "PAD")

                    {
                        throw Error($"{ip.Name} 周期计数为 8–65535，死区为 0–255 拍且小于周期计数。");
                    }
                    break;
                case Registers:
                    if (bank != null)
                    {
                        throw Error("mem_ahb 只能由一组寄存器独占。");
                    }
                    if (ip.Parameter is < 1 or > Ag32AhbMap.MaxWords || ip.Source != "AHB" || ip.Target != "local")

                    {
                        throw Error($"AHB-Lite 寄存器组支持 1–{Ag32AhbMap.MaxWords} 个 32 位寄存器。");
                    }
                    bank = ip;
                    break;
                case Sync when ip.Parameter is 2 or 3:
                case Debounce when ip.Parameter is >= 1 and <= 16777216:
                case Edge when ip.Parameter is >= 1 and <= 3:
                    break;
                default:
                    throw Error($"{ip.Name} 参数超出范围。同步 2–3 级，消抖 1–16777216 拍，捕获模式 1–3。");
            }
            if ((!ip.OwnsWord || ip.Kind == Open) && ip.Kind != Ag32SoftIpKind.Encoder && ip.Target is not ("gpio" or "local") &&
                (!Regex.IsMatch(ip.Target, @"\Astatus\.(?:[0-9]|[12][0-9]|3[01])\z") || !bits.Add(ip.Target)))

            {
                throw Error($"{ip.Name} 的状态位无效或已被占用。");
            }
            if (ip.Kind == Edge && ip.Target == "local")

            {
                throw Error($"{ip.Name} 需要连接 GPIO 或 AHB 状态位以便清除事件。");
            }
            foreach (var signal in Outputs(ip))
            {
                sources.Add(signal, ip);
            }
        }
        if (bank is null && bits.Count != 0)
        {
            throw Error("使用状态位需要添加 AHB-Lite 寄存器组。");
        }
        if ((encoder || words.Count != 0) && bank is null)
        {
            throw Error("当前设计有模块需要 AHB-Lite 寄存器组。");
        }
        if (words.Keys.Any(w => w >= bank!.Parameter))
        {
            throw Error("字序号超出寄存器组范围，请扩容或改选字序号。");
        }
        if (bank != null)
        {
            (bank.Map ?? new Ag32AhbMap()).Validate(bank, ips);
            Ag32IpLayout.ValidateWindows(bank, ips);
        }
        var layout = new Ag32RegisterBank(ips);
        var duplicatePin = Ports(ips).GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicatePin != null)
        {
            throw Error($"引脚 {duplicatePin.Key} 与其他模块或拆分后的端口重名，请调整实例名。");
        }
        foreach (var target in bits)
        {
            var bit = int.Parse(target.AsSpan(7));
            if (layout.Reserved(bit) is { } owner)
            {
                throw Error($"AHB 状态位 {bit} 已由 {owner} 占用，请选择空闲状态位。");
            }
        }
        var visited = new HashSet<string>();
        var visiting = new HashSet<string>();
        foreach (var ip in ips)
        {
            Visit(ip);
        }

        void Visit(Ag32SoftIp ip)
        {
            if (visited.Contains(ip.Name) || ip.Kind is Registers or Ag32SoftIpKind.Encoder ||
                ip.Kind == Pwm && ip.Source == "off" || ip.IsSerial && ip.Source == "PAD")
            {
                return;
            }
            if (!visiting.Add(ip.Name))
            {
                throw Error($"{ip.Name} 的数据通路存在环路。");
            }
            var index = 0;
            foreach (var source in ip.InputSources)
            {
                var width = ip.Settings == null ? 1 : ip.Package!.Layout!.Width(ip.Package.Layout.Inputs[index++].Width, ip.Settings);
                if (source == "MCU" || source == "zero" && ip.Settings != null)
                {
                    continue;
                }
                if (source == "PAD" || Regex.IsMatch(source, @"\Aport\.[A-Za-z_][A-Za-z0-9_]{0,62}\z"))
                {
                    if (ip.Kind != Sync)
                    {
                        throw Error($"{ip.Name} 的外部输入请先连接单比特同步器。");
                    }
                    continue;
                }
                if (!sources.TryGetValue(source, out var producer))

                {
                    throw Error($"{ip.Name} 找不到输入 {source}，请重新接线。");
                }
                if (producer.Kind == Registers)
                {
                    var fields = source.Split('.');
                    var word = int.Parse(fields[1]);
                    var offset = int.Parse(fields[2]);
                    if (offset + width > 32 || words.TryGetValue(word, out var dedicated) && !dedicated.ExposesWordBit(offset + width - 1))

                    {
                        throw Error($"{ip.Name} 输入的 {width} 位超出字 {word} 可用范围，或该字已被占用。");
                    }
                }
                else if (producer.SignalWidth(source) != width)

                {
                    throw Error($"{source} 为 {producer.SignalWidth(source)} 位，{ip.Name} 需要 {width} 位，请选择匹配的信号。");
                }
                Visit(producer);
            }
            visiting.Remove(ip.Name);
            visited.Add(ip.Name);
        }
    }

    // 同步器和开放包都可以混用 MCU GPIO 与封装脚，按端口判断归属。
    internal static IEnumerable<Ag32VerilogPort> Pads(Ag32SoftIp[] ips) => Ports(ips, padsOnly: true);

    internal static void CheckConnections(Ag32SoftIp[] ips, IReadOnlyList<Ag32InterconnectLink> links,
        IReadOnlyList<Ag32VerilogPort>? ports, IReadOnlyList<Ag32PinAssignment> pins)
    {
        if (ips.Length == 0)
        {
            return;
        }
        var pads = Pads(ips).ToHashSet();
        foreach (var port in Ports(ips))
        {
            var link = links.FirstOrDefault(l => l.Port.Name == port.Name);
            if (ports != null && !ports.Contains(port))
            {
                throw Error($"轻量 IP 端口 {port.Name} 缺失或位宽、方向不一致。");
            }
            if (pads.Contains(port))
            {
                if (port.Direction == "INOUT" && pins.Any(p => p.Function == port.Name && p.Direction is not (null or "INOUT")))

                {
                    throw Error($"{port.Name} 是开漏双向脚，请将方向设为 INOUT。");
                }
                if (port.Direction != "INOUT" && pins.Any(p => p.Function == port.Name && p.Direction != null && p.Direction != port.Direction))

                {
                    throw Error($"{port.Name} 的封装脚方向应为 {port.Direction}。");
                }
                if (link != null)
                {
                    throw Error($"{port.Name} 已选择封装脚，请在轻量 IP 中修改接线。");
                }
            }
            else if (link?.Port != port || link.ToLogic && !link.RegisterWrite)

            {
                throw Error($"{port.Name} 需要保留轻量 IP 的 {port.Left + 1} 位连接，写入线需寄存一拍。");
            }
        }
        foreach (var ip in ips)
        {
            if (ports != null && ip.Source.StartsWith("port.", StringComparison.Ordinal) &&
                !ports.Contains(new(ip.Source[5..], "INPUT", 0, 0)))

            {
                throw Error($"{ip.Name} 需要已有的单比特输入 {ip.Source[5..]}。");
            }
            if (pins.Any(p => p.Name?.StartsWith($"SX_{ip.Name}_", StringComparison.Ordinal) == true))

            {
                throw Error($"引脚名与 {ip.Name} 的 C 接口冲突。");
            }
        }
    }

    internal static void RequireClock(Ag32SoftIp[] ips, decimal? sysMhz)
    {
        if (ips.Any(p => p.Kind == OneWire && p.Parameter != sysMhz))

        {
            throw Error("1-Wire 分频与工程 SYSCLK 不一致，请核对整数 MHz 时钟并在轻量 IP 中重新应用。");
        }
    }

    internal static void RequirePins(Ag32SoftIp[] ips, Ag32PinPlanDocument document)
    {
        RequireClock(ips, document.Clocks.SysMhz);
        foreach (var pad in Pads(ips))

        {
            if (!document.Assignments.Any(p => p.Function == pad.Name))

            {
                throw Error($"{pad.Name} 尚未绑定封装脚，请先完成引脚分配。");
            }
        }
    }

    // 已有 GPIO 保持不动，只为新增端点寻找空位。更名、删除不能使封装脚丢失。
    internal static Ag32InterconnectLink[] Connect(Ag32PinPlanSnapshot snapshot, Ag32InterconnectLink[] links, Ag32SoftIp[] ips)
    {
        Validate(ips);
        RequireClock(ips, snapshot.Clocks.SysMhz);
        var plan = snapshot.Interconnect ?? throw Error("请先读取自定义逻辑工程。");
        var before = Ports(plan.Ips).ToArray();
        var after = Ports(ips).ToArray();
        foreach (var p in before.Except(after))

        {
            if (snapshot.Assignments.Any(a => a.Function == p.Name))
            {
                throw Error($"请先解除 {p.Name} 的封装脚分配。");
            }
        }
        foreach (var p in after.Except(before))

        {
            if (snapshot.VerilogPorts.Any(a => a.Name == p.Name && !before.Contains(a)) ||
                            links.Any(l => l.Port.Name == p.Name && !before.Contains(l.Port)))

            {
                throw Error($"{p.Name} 已存在，请换一个实例名。");
            }
        }
        var gpio = after.Except(Pads(ips)).ToArray();
        var result = links.Where(l => !before.Contains(l.Port) || gpio.Contains(l.Port)).ToList();
        foreach (var port in gpio.Where(p => result.All(l => l.Port != p)))
        {
            var bit = Ag32PinPlanService.FindInterconnectSpace(snapshot, result, "GPIO4", port.Left + 1)
                ?? throw Error($"{port.Name} 没有空闲 GPIO，尝试改用 AHB 状态位。");
            result.Add(new(bit, port)
            {
                RegisterWrite = port.Direction == "INPUT"
            });
        }
        return result.ToArray();
    }
}
