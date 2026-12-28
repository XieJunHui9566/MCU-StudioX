namespace StudioX.Engine;

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using static Ag32SoftIpDesign;

/// <summary>只在用户主动导入时读取包目录，重开、预览和构建只用工程内的副本。</summary>
public sealed record Ag32IpPackage(Ag32IpDescriptor Descriptor, string Verilog)
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 8,
        Converters = { new AccessConverter() }
    };

    // 枚举的默认字符串转换还允许组合名称。权限字段必须精确对应一个接口。
    private sealed class AccessConverter : JsonConverter<Ag32AhbAccess>
    {
        public override Ag32AhbAccess Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                if (reader.ValueTextEquals("RW"u8))
                {
                    return Ag32AhbAccess.RW;
                }
                if (reader.ValueTextEquals("RO"u8))
                {
                    return Ag32AhbAccess.RO;
                }
                if (reader.ValueTextEquals("WO"u8))
                {
                    return Ag32AhbAccess.WO;
                }
            }
            throw new JsonException("寄存器权限应为 RW、RO 或 WO。无寄存器的模块应填 null。");
        }

        public override void Write(Utf8JsonWriter writer, Ag32AhbAccess value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Ag32IpLayout? Layout
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Driver
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Bench
    {
        get; init;
    }
    [JsonIgnore] public Ag32AhbAccess? Access => Descriptor.Access;
    [JsonIgnore] internal string Module => "sx_open_" + Descriptor.Id;
    private const int MaxCode = 32768;
    internal static Ag32IpPackage Parse(string manifest, string verilog, string? driver = null, string? bench = null)
    {
        using var document = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("formatVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var format) || format is not (1 or 2 or 3))

        {
            throw Error("请选择格式 1、2 或 3 的软 IP 清单。");
        }
        var layout = format >= 2 ? root.Deserialize<Ag32IpLayout>(Json) : null;
        if (layout?.Binding != null)
        {
            return Ag32BuiltInIp.Match(layout, manifest, verilog, driver, bench);
        }
        var descriptor = layout?.Metadata ?? root.Deserialize<Ag32IpDescriptor>(Json) ?? throw Error("ip.json 不能为空。");
        var package = new Ag32IpPackage(descriptor, verilog.TrimEnd()) { Layout = layout, Driver = driver, Bench = bench };
        package.Validate();
        return package;
    }

    public static async Task<Ag32IpPackage> ImportAsync(string manifest, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var path = Path.GetFullPath(manifest);
        if (Directory.Exists(path))
        {
            path = Path.Combine(path, "ip.json");
        }
        if (!string.Equals(Path.GetFileName(path), "ip.json", StringComparison.OrdinalIgnoreCase))

        {
            throw Error("请选择软 IP 目录中的 ip.json。");
        }
        async Task<string> Read(string file, int limit)
        {
            if ((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)

            {
                throw Error($"{Path.GetFileName(file)} 必须是普通文件。");
            }
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < 1 || stream.Length > limit)
            {
                throw Error($"{Path.GetFileName(file)} 必须为 1–{limit} 字节。");
            }
            var data = new byte[stream.Length];
            await stream.ReadExactlyAsync(data, token);
            return new UTF8Encoding(false, true).GetString(data).TrimStart('\uFEFF').ReplaceLineEndings("\n").TrimEnd();
        }
        try
        {
            var directory = Path.GetDirectoryName(path)!;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)

            {
                throw Error("请选择实际的软 IP 包目录，不能通过目录链接导入。");
            }
            var json = await Read(path, 16384);
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var v3 = doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("formatVersion", out var number) && number.ValueKind == JsonValueKind.Number &&
                number.TryGetInt32(out var version) && version == 3;
            // 1-Wire 的完整寻址和寄生供电驱动超过 8 KiB。较大文件仍须逐字匹配嵌入模板。
            var dedicated = v3 && doc.RootElement.TryGetProperty("binding", out var binding) && binding.ValueKind == JsonValueKind.String;
            if (!v3 && new FileInfo(path).Length > 4096)
            {
                throw Error("格式 1、2 的清单最大 4096 字节。");
            }
            string? driver = null;
            if (v3)
            {
                var file = Path.Combine(directory, "driver.h.in");
                // 缺失仅允许纯逻辑包。已有的文件仍按原规则读取并校验，不能静默忽略。
                try
                {
                    driver = await Read(file, dedicated ? 16384 : 8192);
                }
                catch (FileNotFoundException) when (!dedicated)
                { /* 由清单中的寄存器定义决定是否必需。 */
                }
            }
            return Parse(json, await Read(Path.Combine(directory, "core.v"), MaxCode),
                driver,
                v3 ? await Read(Path.Combine(directory, "tb.v"), 16384) : null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw Error("无法读取软 IP 包。" + ex.Message);
        }
    }

    internal void Validate()
    {
        var d = Descriptor;
        if (d == null || !Regex.IsMatch(d.Id ?? "", @"\A[a-z][a-z0-9_]{0,23}\z") ||
            !Regex.IsMatch(d.Version ?? "", @"\A[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z") ||
            !Label(d.Title) || (Layout != null ? d != Layout.Metadata :
                d.FormatVersion != 1 || !Label(d.Parameter) || d.Minimum < 1 || d.Maximum > 16777216 ||
                d.DefaultValue < d.Minimum || d.DefaultValue > d.Maximum || d.Access.HasValue && !Enum.IsDefined(d.Access.Value)))

        {
            throw Error("ip.json 的格式、标识、版本或参数范围无效。");
        }
        if (string.IsNullOrWhiteSpace(Verilog) || Encoding.UTF8.GetByteCount(Verilog) > MaxCode ||
            Verilog.Any(c => char.IsControl(c) && c is not ('\n' or '\t')) ||
            Verilog.Contains("@StudioX", StringComparison.OrdinalIgnoreCase) ||
            Verilog.IndexOfAny(['`', '"', '\\']) >= 0)

        {
            throw Error("core.v 不能包含预处理指令、字符串、转义标识或生成区标记。");
        }
        var source = Regex.Replace(Verilog, @"//[^\n]*|/\*[\s\S]*?\*/", " ");
        if (source.Contains("/*", StringComparison.Ordinal) || Regex.IsMatch(source,
            @"\$(?!clog2\b)|\b(?:initial|final|force|release|fork|forever|while|import|export|bind|interface|program|primitive|specify|defparam|always_latch)\b"))

        {
            throw Error("软 IP 仅接受可综合的单模块逻辑，不支持仿真过程、系统任务和外部调用。");
        }
        if (Regex.Matches(source, @"\b(?:module|endmodule)\b").Count != 2 || !Regex.IsMatch(source, @"\bendmodule\s*\z"))

        {
            throw Error("core.v 必须只包含一个完整模块。");
        }
        if (Layout?.FormatVersion != 3 && (Driver != null || Bench != null))

        {
            throw Error("只有格式 3 支持驱动和自检模板。");
        }
        if (Layout != null)
        {
            Layout.Validate(Module, source);
            if (Layout.FormatVersion == 3)
            {
                Ag32IpTemplates.Validate(this);
            }
            return;
        }

        // 逐个核对 ANSI 端口，避免宽度或方向错误被 Verilog 隐式补齐。
        var header = Regex.Match(source, @"\A\s*module\s+(\w+)\s*#\s*\(\s*parameter\s+VALUE\s*=\s*([1-9][0-9]*)\s*\)\s*\(([^()]*)\)\s*;");
        if (!header.Success || header.Groups[1].Value != Module || header.Groups[2].Value != d.DefaultValue.ToString() ||
            source.AsSpan(header.Length).Contains('#'))

        {
            throw Error($"需要一个模块 {Module} #(parameter VALUE = {d.DefaultValue})，请核对默认值和模块边界。");
        }
        var ports = new HashSet<string> { "inputclk", "inputresetn", "inputdin", "outputdout" };
        if (Access is Ag32AhbAccess.WO or Ag32AhbAccess.RW)
        {
            ports.Add("input[31:0]control");
            ports.Add("inputpost");
        }
        if (Access is Ag32AhbAccess.RO or Ag32AhbAccess.RW)
        {
            ports.Add("output[31:0]result");
        }
        foreach (var part in header.Groups[3].Value.Split(','))
        {
            var port = Regex.Match(part, @"\A\s*(input|output)\s+(?:(wire|reg)\s+)?(\[\s*31\s*:\s*0\s*\]\s*)?(\w+)\s*\z");
            if (!port.Success || port.Groups[1].Value == "input" && port.Groups[2].Value == "reg" ||
                !ports.Remove(port.Groups[1].Value + (port.Groups[3].Success ? "[31:0]" : "") + port.Groups[4].Value))

            {
                throw Error("core.v 端口的名称、位宽或方向与清单不一致：" + part.Trim());
            }
        }
        if (ports.Count != 0)
        {
            throw Error("core.v 缺少必需端口：" + string.Join("、", ports));
        }
    }

    internal static bool Label(string? text) => !string.IsNullOrWhiteSpace(text) && Regex.IsMatch(text, @"\A[\p{L}\p{Nd} _().·-]{1,36}\z");
}
