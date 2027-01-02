namespace StudioX.Application;

using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using StudioX.Foundation;

public static partial class GraphicalHardwareService
{
    private static ResourceMap Parse(string format, string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (text.Length > MaximumConfigurationBytes)

        {
            throw new StudioXException("GRAPHICAL_CONFIG", "配置文件过大。");
        }
        var map = new ResourceMap();
        try
        {
            switch (format)
            {
                case ".ioc":
                    ReadCube(map, text, token);
                    break;
                case ".gdc":
                    ReadGd(map, text, token);
                    break;
                case ".atwp":
                    ReadAt(map, text, token);
                    break;
                case ".pysprj":
                    using (var json = JsonDocument.Parse(text))
                    {
                        if (json.RootElement.ValueKind != JsonValueKind.Object ||
                            !json.RootElement.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                            !version.TryGetInt32(out var value) || value != 6)

                        {
                            throw new StudioXException("GRAPHICAL_CONFIG", "暂不支持此 PY32Studio 格式。");
                        }
                    }
                    break;
                default:
                    throw new StudioXException("GRAPHICAL_CONFIG", "未识别的图形工程配置格式。");
            }
        }
        catch (Exception error) when (error is XmlException or JsonException)
        {
            throw new StudioXException("GRAPHICAL_CONFIG", "厂商配置不完整或格式错误。" + error.Message, error);
        }
        return map;
    }

    private static bool Id(string value) => value.Length is > 0 and <= 64 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static bool Scalar(string value) => value.Length is > 0 and <= 96 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || "_-,./()+* ".Contains(c));

    private static bool IsPin(string value) => value.Length is 3 or 4 && value[0] == 'P' &&
        value[1] is >= 'A' and <= 'Z' && int.TryParse(value.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var pin) && pin <= 15;

    private static void AddPin(ResourceMap map, string name, string signal, int line, string? label = null)
    {
        if (!IsPin(name) || !Scalar(signal))
        {
            return;
        }
        var labeled = label != null && Id(label);
        var entry = map.Record(Pin, name, labeled ? $"{signal} · {label}" : signal, line);
        if (labeled)
        {
            entry.Symbols.UnionWith([label + "_Pin", label + "_GPIO_Port"]);
        }
        if (signal.Any(char.IsDigit) && Id(signal))
        {
            entry.Symbols.Add(signal);
        }
    }

    private static void AddPeripheral(ResourceMap map, string name, string value, int line)
    {
        if (!Id(name))
        {
            return;
        }
        var entry = map.Record(Peripheral, name, value.Length == 0 ? "已配置" : value, line);
        entry.Symbols.UnionWith(["MX_" + name + "_Init", "msd_" + name + "_init", "wk_" + name + "_init",
            "wk_" + name + "_config", name + "_IRQHandler", name + "_IRQn"]);
        if (name.Any(char.IsDigit))
        {
            entry.Symbols.Add("h" + name);
        }
        if (name.StartsWith("USART", StringComparison.Ordinal) || name.StartsWith("UART", StringComparison.Ordinal) ||
            name.StartsWith("LPUART", StringComparison.Ordinal))
        {
            var number = new string(name.TakeLast(3).Where(char.IsDigit).ToArray());
            entry.Symbols.Add("MX_" + name + "_UART_Init");
            entry.Symbols.Add("MX_" + name + "_USART_Init");
            if (number.Length > 0 && !name.StartsWith("LPUART", StringComparison.Ordinal))
            {
                entry.Symbols.Add("huart" + number);
            }
        }
    }

    private static void AddInterrupt(ResourceMap map, string name, string value, int line)
    {
        if (!Scalar(name))
        {
            return;
        }
        var entry = map.Record(Interrupt, name, value, line);
        if (name.EndsWith("_IRQn", StringComparison.Ordinal))
        {
            var stem = name[..^5];
            entry.Symbols.Add(stem + "_IRQHandler");
            entry.Symbols.Add(stem + "_Handler");
        }
    }

    private static void AddClock(ResourceMap map, string name, string value, int line)
    {
        if (!Id(name) || !Scalar(value))
        {
            return;
        }
        var entry = map.Record(Clock, name, value, line);
        entry.Symbols.UnionWith(["SystemClock_Config", "wk_system_clock_config", "system_clock_config", "SystemCoreClockUpdate"]);
        if (name is "SYSCLK" or "HCLK")
        {
            entry.Symbols.Add("SystemCoreClock");
        }
    }

    private static IEnumerable<(string Section, string Key, string Value, int Line)> Fields(string text, CancellationToken token)
    {
        var section = "";
        var line = 0;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } raw)
        {
            token.ThrowIfCancellationRequested();
            if (++line > 100_000)
            {
                throw new StudioXException("GRAPHICAL_CONFIG", "配置行数超过展示上限。");
            }
            if (raw.StartsWith('['))
            {
                section = raw.Trim();
                continue;
            }
            if (raw.Length is 0 or > 2048 || raw[0] is '#' or ';')
            {
                continue;
            }
            var equals = raw.IndexOf('=');
            if (equals is > 0 and < 256)
            {
                yield return (section, raw[..equals].Trim(), raw[(equals + 1)..].Trim(), line);
            }
        }
    }

    private static void ReadCube(ResourceMap map, string text, CancellationToken token)
    {
        var peripherals = new Dictionary<string, int>();
        var settingsLines = new Dictionary<string, int>();
        var settings = new Dictionary<string, SortedDictionary<string, string>>();
        var pins = new List<(string Key, string Signal, int Line)>();
        var labels = new Dictionary<string, string>();
        var hasList = false;
        foreach (var (_, key, value, line) in Fields(text, token))
        {
            var parts = key.Split('.');
            if (parts is ["Mcu", var ip] && ip.StartsWith("IP", StringComparison.Ordinal) &&
                ip.Length > 2 && (ip == "IPNb" || ip[2..].All(char.IsAsciiDigit)))
            {
                hasList = true;
                if (ip != "IPNb" && Id(value) && value is not ("RCC" or "NVIC" or "SYS"))

                {
                    peripherals.TryAdd(value, line);
                }
            }
            else if (parts is [var pin, "Signal"])
            {
                pins.Add((pin, value, line));
            }
            else if (parts is [var port, "GPIO_Label"] && Id(value))
            {
                labels[port] = value;
            }
            else if (parts is ["Dma", var request, var number, "Instance"] && Id(request) && Id(number) && Id(value))
            {
                var dma = map.Record(Dma, value, request, line);
                dma.Symbols.UnionWith(["hdma_" + request, value + "_IRQHandler", "MX_DMA_Init"]);
            }
            else if (parts is ["NVIC", var irq] && irq.EndsWith("_IRQn", StringComparison.Ordinal))
            {
                var fields = value.Replace("\\:", ":", StringComparison.Ordinal).Split(':', 4);
                if (fields[0].Equals("true", StringComparison.OrdinalIgnoreCase))

                {
                    AddInterrupt(map, irq, fields.Length >= 3 && Id(fields[1]) && Id(fields[2])
                                            ? $"已启用 · 优先级 {fields[1]} / {fields[2]}" : "已启用", line);
                }
            }
            else if (parts is ["RCC", var clock] && clock.Length > 10 && clock.EndsWith("Freq_Value", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var hz) && hz > 0)

            {
                AddClock(map, clock[..^10], (hz / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture) + " MHz", line);
            }
            else if (parts is [var name, "BaudRate" or "Parity" or "WordLength" or "StopBits" or "Period" or "Prescaler" or
                "Mode" or "Direction" or "ClockSpeed" or "Timing" or "BaudRatePrescaler" or "DataSize" or "CLKPolarity" or "CLKPhase"] &&
                Id(name) && Scalar(value))
            {
                if (IsTimingSensitive(name) && name.Any(char.IsDigit))
                {
                    settingsLines.TryAdd(name, line);
                }
                if (!settings.TryGetValue(name, out var options))
                {
                    settings[name] = options = new(StringComparer.Ordinal);
                }
                options[parts[1]] = value;
            }
        }
        foreach (var (key, signal, line) in pins)
        {
            // PC14-OSC32_IN 等专用名称仍指向同一物理焊盘。
            AddPin(map, key.Split('-')[0], signal, line, labels.GetValueOrDefault(key));
        }
        // 精简配置可能只列外设参数。存在显式 IP 表时不能让残留参数重新引入已移除的外设。
        foreach (var (name, line) in hasList ? peripherals : settingsLines)
        {
            var value = settings.TryGetValue(name, out var fields)
                ? string.Join(" · ", fields.Select(pair => pair.Key + "=" + pair.Value)) : "";
            AddPeripheral(map, name, value, line);
        }
    }

    private static void ReadGd(ResourceMap map, string text, CancellationToken token)
    {
        var supported = false;
        var peripherals = new Dictionary<string, (string Option, int Line)>();
        foreach (var (section, key, value, line) in Fields(text, token))
        {
            var fields = key.Split('.');
            if (section.Length == 0 && key == "FileVersion")
            {
                supported = value == "1";
            }
            else if (section == "[<PeriandPinContent>]")
            {
                if (fields is ["PIN", var pin, "Signal"])
                {
                    AddPin(map, pin, value, line);
                }
                else if (fields is ["PINOUT", "PERIPHERAL", "NODE", var name, var option] &&
                    Id(name) && Scalar(value) && value != "false")
                {
                    if (option == "Mode")
                    {
                        peripherals[name] = (value, line);
                    }
                    else
                    {
                        peripherals.TryAdd(name, ("", line));
                    }
                }
            }
            else if (section == "[<ClockContent>]" && fields is ["RCU", var clock])
            {
                AddClock(map, clock, value, line);
            }
            else if (section == "[<DMAConfigContent>]" && fields is ["DMA", _, var channel, "DMA Request"] && Id(channel) && Id(value))

            {
                map.Record(Dma, channel, value, line);
            }
            else if (section == "[<NVICConfigContent>]" && key.StartsWith("NVIC.", StringComparison.Ordinal) &&
                key.EndsWith("##Enabled", StringComparison.Ordinal) && value.Equals("true", StringComparison.OrdinalIgnoreCase))

            {
                AddInterrupt(map, key[5..^9], "已启用", line);
            }
        }
        if (!supported)
        {
            throw new StudioXException("GRAPHICAL_CONFIG", "暂不支持此 GD32 配置版本。");
        }
        foreach (var (name, field) in peripherals)
        {
            AddPeripheral(map, name, field.Option, field.Line);
        }
    }

    private static void ReadAt(ResourceMap map, string text, CancellationToken token)
    {
        using var input = new StringReader(text);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumConfigurationBytes
        });
        var root = XDocument.Load(reader, LoadOptions.SetLineInfo).Root;
        if (root?.Name != "Root")
        {
            throw new StudioXException("GRAPHICAL_CONFIG", "未找到 AT32 工程根节点。");
        }
        foreach (var section in root.Elements())
        {
            token.ThrowIfCancellationRequested();
            var kind = section.Name.LocalName;
            foreach (var item in section.Elements())
            {
                var line = ((IXmlLineInfo)item).LineNumber;
                var key = item.Name.LocalName;
                if (kind == "PINInfo" && key == "PinSub")

                {
                    AddPin(map, (string?)item.Attribute("pinname") ?? "", (string?)item.Attribute("signalname") ?? "", line);
                }
                else if (kind == "ClockConfiguration" && !item.HasElements)
                {
                    AddClock(map, key, item.Value, line);
                }
                else if (kind == "NVIC" && !item.HasElements && item.Value.StartsWith("1;", StringComparison.Ordinal))

                {
                    AddInterrupt(map, key, "已启用", line);
                }
            }
            if (kind is "SYSTEM" or "DEBUG" or "CRM")
            {
                continue;
            }
            var mode = section.Element("Mode")?.Elements("ModeSub").FirstOrDefault(node => Scalar((string?)node.Attribute("value") ?? ""));
            if (mode != null && Id(kind) && kind.Any(char.IsDigit))

            {
                AddPeripheral(map, kind, mode.Attribute("value")!.Value, ((IXmlLineInfo)mode).LineNumber);
            }
        }
    }
}
