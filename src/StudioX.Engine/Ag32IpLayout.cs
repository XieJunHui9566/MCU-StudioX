namespace StudioX.Engine;

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using static Ag32SoftIpDesign;

internal sealed class Ag32IpWidthConverter : JsonConverter<Ag32IpWidth>
{
    public override Ag32IpWidth Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Number when reader.TryGetInt32(out var bits) => new(bits),
            JsonTokenType.String => new(0, reader.GetString()),
            _ => throw new JsonException("位宽只能是 1–32 的整数或参数名。")
        };
    public override void Write(Utf8JsonWriter writer, Ag32IpWidth width, JsonSerializerOptions options)
    {
        if (width.Parameter == null)
        {
            writer.WriteNumberValue(width.Bits);
        }
        else
        {
            writer.WriteStringValue(width.Parameter);
        }
    }
}

/// <summary>格式 2 的端口顺序只用于保存实例配置，生成 Verilog 时始终使用具名连接。</summary>
public sealed partial record Ag32IpLayout(int FormatVersion, string Id, string Version, string Title,
    ImmutableArray<Ag32IpParameter> Parameters, ImmutableArray<Ag32IpPort> Inputs,
    ImmutableArray<Ag32IpPort> Outputs, ImmutableArray<Ag32IpRegister> Registers)
{
    internal Ag32IpDescriptor Metadata => new(FormatVersion, Id, Version, Title, "", 0, 0, 0, null);

    public bool Equals(Ag32IpLayout? other) => other != null && Metadata == other.Metadata &&
        WindowBytes == other.WindowBytes && Resources == other.Resources && Binding == other.Binding &&
        AlternateResources == other.AlternateResources && EqualFields(StatusFields, other.StatusFields) &&
        EqualFields(CommandFields, other.CommandFields) &&
        Parameters.SequenceEqual(other.Parameters) && Inputs.SequenceEqual(other.Inputs) &&
        Outputs.SequenceEqual(other.Outputs) && Registers.SequenceEqual(other.Registers);
    private static bool EqualFields(ImmutableArray<Ag32IpField> a, ImmutableArray<Ag32IpField> b) =>
        a.IsDefault ? b.IsDefault : !b.IsDefault && a.SequenceEqual(b);
    public override int GetHashCode() => Metadata.GetHashCode();

    public int Width(Ag32IpWidth width, Ag32IpSettings config)
    {
        if (width.Parameter == null)
        {
            return width.Bits;
        }
        for (var i = 0; i < Parameters.Length; i++)

        {
            if (Parameters[i].Name == width.Parameter)
            {
                return config.Values[i];
            }
        }
        throw Error($"找不到位宽参数 {width.Parameter}。");
    }

    public Ag32IpSettings Defaults()
    {
        var values = new Ag32IpSettings([.. Parameters.Select(p => p.DefaultValue)], [],
            [.. Outputs.Select(_ => "local")], [.. Enumerable.Range(0, Registers.Length)]);
        return values with
        {
            Sources = [.. Inputs.Select(p => Width(p.Width, values) <= 8 ? "MCU" : "zero")]
        };
    }

    // 只占用未接线的字。已有自定义权限优先，新增字才可补齐缺少的方向。
    public bool TryBind(Ag32SoftIp bank, IEnumerable<Ag32SoftIp> blocks, out Ag32IpSettings config, out Ag32SoftIp updatedBank)
    {
        config = Defaults();
        updatedBank = bank;
        if (Binding != null)
        {
            throw Error("专用包请通过对应的硬件接口挂载。");
        }
        if (Registers.IsEmpty)
        {
            return true;
        }
        if (HasRegisterWindow)
        {
            return TryBindWindow(bank, blocks.ToArray(), config, out config, out updatedBank);
        }
        if (!Ag32AhbMap.TryAllocate(bank, blocks, [.. Registers.Select(r => r.Access)], false, out var slots, out updatedBank))

        {
            return false;
        }
        config = config with
        {
            Words = [.. slots]
        };
        return true;
    }

    internal void Validate(string module, string source)
    {
        if (FormatVersion is not (2 or 3) || Parameters.IsDefault || Inputs.IsDefault || Outputs.IsDefault || Registers.IsDefault ||
            Parameters.Length > 8 || Inputs.Length > 8 || Outputs.Length > 8 || Registers.Length > Ag32AhbMap.MaxWords ||
            Inputs.Length + Outputs.Length + Registers.Length == 0)

        {
            throw Error($"多端口格式支持最多 8 个参数、8 个输入、8 个输出和 {Ag32AhbMap.MaxWords} 个寄存器，至少声明一个接口。");
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "clk", "resetn" };
        var parameters = new Dictionary<string, Ag32IpParameter>();
        foreach (var p in Parameters)
        {
            if (p == null || !Regex.IsMatch(p.Name ?? "", @"\A[A-Z][A-Z0-9_]{0,15}\z") ||
                !Ag32IpPackage.Label(p.Label) || !names.Add(p.Name!) || p.Minimum < 0 || p.Maximum > 16777216 ||
                p.Minimum > p.DefaultValue || p.DefaultValue > p.Maximum)

            {
                throw Error("参数名、标题、范围或默认值无效。参数名使用大写字母开头，最多 16 个字符。");
            }
            parameters.Add(p.Name!, p);
        }
        var ports = new Dictionary<string, (string Direction, string Range)>
        {
            ["clk"] = ("input", ""),
            ["resetn"] = ("input", "")
        };
        void ValidateField(string? name, Ag32IpWidth width)
        {
            if (!Regex.IsMatch(name ?? "", @"\A[a-z][a-z0-9_]{0,15}\z") || !names.Add(name!))

            {
                throw Error($"端口或寄存器名 {name} 无效或重复。请用小写字母开头，最多 16 个字符。");
            }
            if (width.Parameter == null ? width.Bits is < 1 or > 32 :
                !parameters.TryGetValue(width.Parameter, out var p) || p.Minimum < 1 || p.Maximum > 32)

            {
                throw Error($"{name} 位宽须为 1–32 的常量或整个范围在 1–32 内的参数。");
            }
        }
        void Port(string name, string direction, Ag32IpWidth width)
        {
            if (name is "always" or "assign" or "begin" or "case" or "casex" or "casez" or "default" or
                "edge" or "else" or "end" or "endcase" or "endgenerate" or "endmodule" or "event" or
                "for" or "function" or "generate" or "genvar" or "if" or "inout" or "input" or "integer" or
                "localparam" or "logic" or "module" or "negedge" or "output" or "parameter" or "posedge" or
                "reg" or "signed" or "task" or "time" or "tri" or "unsigned" or "wire" or
                "and" or "or" or "xor" or "xnor" or "nor" or "nand" or "not" or "buf")

            {
                throw Error($"端口名 {name} 与 Verilog 关键字冲突，请修改 ip.json 和 core.v。");
            }
            if (!ports.TryAdd(name, (direction, width.Range)))
            {
                throw Error($"端口 {name} 与生成的寄存器接口重名。");
            }
        }
        foreach (var group in new[] { (Inputs, "input"), (Outputs, "output") })

        {
            foreach (var port in group.Item1)
            {
                if (port == null)
                {
                    throw Error("端口不能为空。");
                }
                ValidateField(port.Name, port.Width);
                Port(port.Name, group.Item2, port.Width);
            }
        }
        foreach (var reg in Registers)
        {
            if (reg == null || !Enum.IsDefined(reg.Access))
            {
                throw Error("寄存器定义无效。");
            }
            ValidateField(reg.Name, reg.Width);
            if (reg.Access != Ag32AhbAccess.RO)
            {
                Port(reg.Name + "_control", "input", reg.Width);
                Port(reg.Name + "_post", "input", new(1));
            }
            if (reg.Access != Ag32AhbAccess.WO)
            {
                Port(reg.Name + "_result", "output", reg.Width);
            }
        }
        ValidateContract();
        var header = Regex.Match(source, @"\A\s*module\s+(\w+)\s*(?:#\s*\(([^()]*)\)\s*)?\(([^()]*)\)\s*;");
        if (!header.Success || header.Groups[1].Value != module || header.Groups[2].Success != (Parameters.Length > 0) ||
            source.AsSpan(header.Length).Contains('#'))
        {
            throw Error($"请检查 {module} 的模块名及参数、端口声明。");
        }
        if (header.Groups[2].Success)

        {
            foreach (var field in header.Groups[2].Value.Split(','))
            {
                var m = Regex.Match(field, @"\A\s*parameter\s+(\w+)\s*=\s*([0-9]+)\s*\z");
                if (!m.Success || !parameters.Remove(m.Groups[1].Value, out var p) ||
                    m.Groups[2].Value != p.DefaultValue.ToString(CultureInfo.InvariantCulture))

                {
                    throw Error("参数声明与 ip.json 不一致。" + field.Trim());
                }
            }
        }
        if (parameters.Count != 0)
        {
            throw Error("缺少参数 " + string.Join("、", parameters.Keys));
        }
        foreach (var field in header.Groups[3].Value.Split(','))
        {
            var m = Regex.Match(field, @"\A\s*(input|output)\s+(?:(wire|reg)\s+)?(\[\s*\w+(?:\s*-\s*1)?\s*:\s*0\s*\]\s*)?(\w+)\s*\z");
            if (!m.Success || !ports.Remove(m.Groups[4].Value, out var expected) || m.Groups[1].Value != expected.Direction ||
                expected.Direction == "input" && m.Groups[2].Value == "reg" ||
                Regex.Replace(m.Groups[3].Value, @"\s+", "") != expected.Range)

            {
                throw Error("端口名、方向或位宽不符。" + field.Trim());
            }
        }
        if (ports.Count != 0)
        {
            throw Error("缺少端口 " + string.Join("、", ports.Keys));
        }
    }
}
