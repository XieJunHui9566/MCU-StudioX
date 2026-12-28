namespace StudioX.Engine.Hdl;

using System.Globalization;
using System.Text.Json;
using StudioX.Foundation;

/// <summary>读取真实 Yosys JSON 网表；不从源码正则猜测逻辑或省略不认识的单元。</summary>
public static class YosysNetlistReader
{
    public static HdlModule[] Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Read(document, default);
    }

    internal static async Task<HdlModule[]> ReadFileAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        return Read(document, token);
    }

    private static HdlModule[] Read(JsonDocument document, CancellationToken token)
    {
        var modules = document.RootElement.GetProperty("modules");
        var definitions = modules.EnumerateObject().ToDictionary(module => module.Name,
            module => new PropertyLookup(module.Value.GetProperty("ports"), token), StringComparer.Ordinal);
        var bits = new BitNames();
        return modules.EnumerateObject().Select(module =>
        {
            token.ThrowIfCancellationRequested();
            var value = module.Value;
            // JsonElement.TryGetProperty 每次反向扫描对象。复用已解析的信号名称和源码位置，避免逐端口扫描整个网表。
            var sources = new Dictionary<string, string?>(StringComparer.Ordinal);
            var declarations = definitions[module.Name];
            var signals = value.GetProperty("netnames").EnumerateObject()
                .OrderBy(signal => signal.Value.GetProperty("hide_name").GetInt32())
                .Select(signal =>
                {
                    token.ThrowIfCancellationRequested();
                    var name = signal.Name;
                    var source = Attribute(signal.Value, "src");
                    if (source is not null && declarations.TryGet(name, out _))
                    {
                        sources[name] = source;
                    }
                    return ReadPort(name, "wire", bits.Read(signal.Value.GetProperty("bits")), signal.Value, source);
                })
                .ToArray();
            var ports = value.GetProperty("ports").EnumerateObject().Select(port =>
            {
                token.ThrowIfCancellationRequested();
                var name = port.Name;
                return ReadPort(name, port.Value.GetProperty("direction").GetString()!, bits.Read(port.Value.GetProperty("bits")),
                    port.Value, sources.GetValueOrDefault(name));
            }).ToArray();
            var cells = value.GetProperty("cells").EnumerateObject().Select(cell =>
            {
                token.ThrowIfCancellationRequested();
                cell.Value.TryGetProperty("port_directions", out var directionTable);
                var directions = new PropertyLookup(directionTable, token);
                var type = cell.Value.GetProperty("type").GetString()!;
                definitions.TryGetValue(type, out var formalPorts);
                var connections = cell.Value.GetProperty("connections").EnumerateObject().Select(port =>
                {
                    var name = port.Name;
                    var declared = formalPorts.TryGet(name, out var formal);
                    var direction = directions.TryGet(name, out var dir)
                        ? dir.GetString() : declared ? formal.GetProperty("direction").GetString() : null;
                    if (direction is not ("input" or "output" or "inout"))

                    {
                        throw new StudioXException("HDL_PORT_DIRECTION", $"{module.Name}.{cell.Name}.{name} 没有有效端口方向，请检查模块声明或补充黑盒端口。");
                    }
                    var pins = bits.Read(port.Value);
                    return declared ? ReadPort(name, direction, pins, formal, null)
                        : new HdlPort(name, direction, pins);
                }).ToArray();
                var parameters = cell.Value.GetProperty("parameters").EnumerateObject()
                    .ToDictionary(parameter => parameter.Name, parameter => parameter.Value.ToString());
                return new HdlCell(cell.Name, type, connections,
                    parameters, Attribute(cell.Value, "src"));
            }).ToArray();
            return new HdlModule(module.Name, ports, cells, signals, Attribute(value, "src"),
                Attribute(value, "top")?.EndsWith('1') == true, Attribute(value, "blackbox")?.EndsWith('1') == true);
        }).OrderByDescending(module => module.IsTop).ThenBy(module => module.Name, StringComparer.Ordinal).ToArray();
    }

    private static HdlPort ReadPort(string name, string direction, string[] bits, JsonElement declaration, string? source) =>
        new(name, direction, bits, declaration.TryGetProperty("offset", out var offset) ? offset.GetInt32() : 0,
            declaration.TryGetProperty("upto", out var upto) && upto.GetInt32() == 1)
        {
            Source = source,
            IsGenerated = declaration.TryGetProperty("hide_name", out var hidden) && hidden.GetInt32() == 1
        };

    // 内置单元通常只有几个端口，无需为每个单元创建字典。宽接口的方向和声明只索引一次。
    private readonly struct PropertyLookup
    {
        private readonly JsonElement source;
        private readonly Dictionary<string, JsonElement>? index;

        internal PropertyLookup(JsonElement source, CancellationToken token)
        {
            this.source = source;
            if (source.ValueKind != JsonValueKind.Object || source.GetPropertyCount() <= 16)
            {
                return;
            }
            index = new(source.GetPropertyCount(), StringComparer.Ordinal);
            foreach (var property in source.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                index[property.Name] = property.Value;
            }
        }

        internal bool TryGet(string name, out JsonElement property)
        {
            if (index is not null)
            {
                return index.TryGetValue(name, out property);
            }
            property = default;
            return source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out property);
        }
    }

    // 各端口、信号和单元连接反复引用同一个位号。缓存限于本次读取，按页分配以兼容稀疏网表。
    private sealed class BitNames
    {
        private readonly string?[][] pages = new string[512][];

        internal string[] Read(JsonElement value)
        {
            var pins = new string[value.GetArrayLength()];
            var index = 0;
            foreach (var bit in value.EnumerateArray())
            {
                if (bit.ValueKind == JsonValueKind.Number)
                {
                    if (bit.TryGetInt32(out var id) && id > 0 && id / 256 < pages.Length)
                    {
                        var page = pages[id / 256] ??= new string[256];
                        pins[index++] = page[id % 256] ??= string.Create(CultureInfo.InvariantCulture, $"n{id}");
                    }
                    else
                    {
                        pins[index++] = "n" + bit.GetRawText();
                    }
                }
                else
                {
                    pins[index++] = bit.ValueEquals("0"u8) ? "0" : bit.ValueEquals("1"u8) ? "1" :
                        bit.ValueEquals("x"u8) ? "x" : bit.ValueEquals("z"u8) ? "z" : bit.GetString()!;
                }
            }
            return pins;
        }
    }

    private static string? Attribute(JsonElement value, string name) =>
        value.TryGetProperty("attributes", out var attributes) && attributes.TryGetProperty(name, out var attribute)
            ? attribute.ToString() : null;
}
