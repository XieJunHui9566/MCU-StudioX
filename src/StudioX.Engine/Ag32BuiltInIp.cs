namespace StudioX.Engine;

using System.Collections.Concurrent;
using System.Text.Json;
using static Ag32SoftIpDesign;

/// <summary>专用接线保留 GPIO、共享状态字、开漏及总线从端语义。外部文件不能选择任意生成器。</summary>
public static class Ag32BuiltInIp
{
    private const string Prefix = "StudioX.Ag32.Library.";
    private static readonly ConcurrentDictionary<string, Ag32IpPackage> Packages = new();
    private static readonly Dictionary<string, string> Names = typeof(Ag32BuiltInIp).Assembly.GetManifestResourceNames()
        .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal))
        .ToDictionary(n => n[Prefix.Length..].Replace('\\', '/'));

    public static IEnumerable<Ag32IpPackage> Catalog() => Names.Keys
        .Where(n => n.EndsWith("/ip.json", StringComparison.Ordinal))
        .Order(StringComparer.Ordinal).Select(n => Load(n.Split('/')[0]));

    internal static IEnumerable<Ag32IpPackage> OpenTemplates() => Catalog().Where(p => p.Layout!.Binding == null);

    private static string FileText(string id, string file)
    {
        if (!Names.TryGetValue(id + "/" + file, out var name))
        {
            throw Error($"内置 IP 文件缺失。{id}/{file}");
        }
        using var reader = new StreamReader(typeof(Ag32BuiltInIp).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd().ReplaceLineEndings("\n").TrimEnd();
    }

    public static Ag32IpPackage For(Ag32SoftIpKind kind) =>
        kind == Ag32SoftIpKind.Open || !Enum.IsDefined(kind) ? throw Error("未知的专用接线类型。") :
        Load(kind.ToString().ToLowerInvariant());

    internal static Ag32IpPackage Load(string id) => Packages.GetOrAdd(id, static key =>
    {
        var manifest = FileText(key, "ip.json");
        var core = FileText(key, "core.v");
        var bench = FileText(key, "tb.v");
        var layout = JsonSerializer.Deserialize<Ag32IpLayout>(manifest, Ag32IpPackage.Json)!;
        if (layout.Id != key || layout.FormatVersion != 3 || layout.Resources == null)

        {
            throw Error($"{key} 内置 IP 清单不一致。");
        }
        var driver = layout.Binding != null || Names.ContainsKey(key + "/driver.h.in") ? FileText(key, "driver.h.in") : null;
        if (layout.Binding == null)
        {
            return Ag32IpPackage.Parse(manifest, core, driver, bench);
        }
        if (!Enum.TryParse<Ag32SoftIpKind>(layout.Binding, out var kind) || !Enum.IsDefined(kind) ||
            kind == Ag32SoftIpKind.Open || kind.ToString().ToLowerInvariant() != key || kind.ToString() != layout.Binding ||
            !bench.Contains("$fatal(") || !bench.Contains("STUDIOX_IP_PASS"))

        {
            throw Error($"{key} 专用接线或自检定义无效。");
        }
        return new(layout.Metadata, core)
        {
            Layout = layout,
            Driver = driver,
            Bench = bench
        };
    });

    // 专用包可含多模块、初值、硬件原语和完整驱动。只返回嵌入副本，绝不执行目录中的替代模板。
    internal static Ag32IpPackage Match(Ag32IpLayout layout, string json, string core, string? driver, string? bench)
    {
        if (!Enum.TryParse<Ag32SoftIpKind>(layout.Binding, out var kind) || !Enum.IsDefined(kind) ||
            kind == Ag32SoftIpKind.Open || kind.ToString().ToLowerInvariant() != layout.Id)

        {
            throw Error("无法识别专用 IP 接线。");
        }
        var package = For(kind);
        if (json != FileText(layout.Id, "ip.json") || core != package.Verilog || driver != package.Driver || bench != package.Bench)

        {
            throw Error("专用 IP 与当前程序内置的格式 3 包不一致。自定义模块请使用开放包接口。");
        }
        return package;
    }

    public static int Value(Ag32SoftIp ip, string key) => key switch
    {
        "CHANNELS" => ip.Channels,
        "DIVIDER" => ip.Divider,
        "DEAD" => ip.DeadTicks,
        "CENTER" => ip.Center ? 1 : 0,
        "LEAD" => ip.LeadTicks,
        "TAIL" => ip.TailTicks,
        "LSB" => ip.LsbFirst ? 1 : 0,
        "ACTIVE" => ip.ActiveTicks,
        "IDLE" => ip.IdleTicks,
        "INVERT" => ip.Inverted ? 1 : 0,
        "POWER" => ip.StrongPullup ? 1 : 0,
        "MODE" when ip.Kind != Ag32SoftIpKind.Edge => ip.Mode,
        "SAMPLE" => ip.Mode,
        "STAGES" or "MODE" or "SAMPLES" or "SPAN" or "TICKS" or "BITS" or "MHZ" or "WORDS" => ip.Parameter,
        _ => throw Error($"找不到专用 IP 参数 {key}。")
    };

    // 与 Value 共用清单键。布尔参数先按清单验范围，不能把任意非零整数折成 true。
    public static Ag32SoftIp WithParameter(Ag32SoftIp ip, string key, int value)
    {
        if (ip.Kind == Ag32SoftIpKind.Open ||
            For(ip.Kind).Layout!.Parameters.FirstOrDefault(p => p.Name == key) is not { } spec)

        {
            throw Error($"{ip.Name} 没有专用参数 {key}。");
        }
        if (value < spec.Minimum || value > spec.Maximum)

        {
            throw Error($"{ip.Name} 的{spec.Label}应在 {spec.Minimum}–{spec.Maximum} 范围内。");
        }
        return key switch
        {
            "CHANNELS" => ip with { Channels = value },
            "DIVIDER" => ip with { Divider = value },
            "DEAD" => ip with { DeadTicks = value },
            "CENTER" => ip with { Center = value != 0 },
            "LEAD" => ip with { LeadTicks = value },
            "TAIL" => ip with { TailTicks = value },
            "LSB" => ip with { LsbFirst = value != 0 },
            "ACTIVE" => ip with { ActiveTicks = value },
            "IDLE" => ip with { IdleTicks = value },
            "INVERT" => ip with { Inverted = value != 0 },
            "POWER" => ip with { StrongPullup = value != 0 },
            "MODE" or "SAMPLE" when ip.Kind != Ag32SoftIpKind.Edge => ip with { Mode = value },
            "STAGES" or "MODE" or "SAMPLES" or "SPAN" or "TICKS" or "BITS" or "MHZ" or "WORDS" => ip with { Parameter = value },
            _ => throw Error($"找不到专用 IP 参数 {key}。")
        };
    }

    internal static void ValidateInstance(Ag32SoftIp ip)
    {
        foreach (var p in ip.Definition.Layout!.Parameters)
        {
            var value = Value(ip, p.Name);
            if (value < p.Minimum || value > p.Maximum)

            {
                throw Error($"{ip.Name} 的{p.Label}应在 {p.Minimum}–{p.Maximum} 范围内。");
            }
        }
    }

    internal static string Core(Ag32SoftIpKind kind) => For(kind).Verilog.Split("\n// @section ", 2)[0];
    internal static string Section(Ag32SoftIpKind kind, string part) =>
        For(kind).Verilog.Split("\n// @section " + part + "\n", 2)[1].Split("\n// @section ", 2)[0];

    internal static string Driver(Ag32SoftIp ip, Ag32SoftIp? bank = null, bool mapped = false)
    {
        var text = ip.Definition.Driver!;
        if (ip.Kind == Ag32SoftIpKind.Registers)

        {
            text = text.Split("\n// @section mapped\n", 2)[mapped ? 1 : 0];
        }
        return text.Replace("@BUS@", "SX_" + ip.Name).Replace("@BANK@", "SX_" + bank?.Name)
            .Replace("@WORD@", ip.Word.ToString()).Replace("@VALUE@", ip.Parameter.ToString())
            .Replace("@CHANNELS@", ip.Channels.ToString()).Replace("@DIVIDER@", ip.Divider.ToString())
            .Replace("@PERIOD@", (ip.Kind == Ag32SoftIpKind.Spi ? ip.ActiveTicks + ip.IdleTicks :
                ip.Parameter * (ip.Center ? 2 : 1)).ToString())
            .Replace("@DEAD@", ip.DeadTicks.ToString()).Replace("@FAULT@", ip.PwmFaultBit.ToString())
            .Replace("@MHZ@", ip.Parameter.ToString()).Replace("@POWER@", ip.StrongPullup ? "1" : "0")
            .Replace("@BASE@", Ag32RegisterBank.Base);
    }
}
