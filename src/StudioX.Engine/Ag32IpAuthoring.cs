namespace StudioX.Engine;

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Ag32SoftIpDesign;

/// <summary>从内置模板制作或从开放包派生新版本。向导和手写包走同一份清单与源码校验。</summary>
public static class Ag32IpAuthoring
{
    private static readonly JsonSerializerOptions Output = new(Ag32IpPackage.Json)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions Compact = new(Output) { WriteIndented = false };
    public static string Manifest(Ag32IpLayout layout)
    {
        var text = JsonSerializer.Serialize(layout, Output);
        // 不能因重新缩进而让原本符合 16 KiB 限制的多位域清单无法归档。
        return Encoding.UTF8.GetByteCount(text) <= 16384 ? text : JsonSerializer.Serialize(layout, Compact);
    }

    public static Ag32IpLayout[] Templates() => [.. Ag32BuiltInIp.OpenTemplates().Select(p => p.Layout!)];

    public static void CheckIdentity(string id, string version)
    {
        if (!Regex.IsMatch(id, @"\A[a-z][a-z0-9_]{0,23}\z") ||
            Regex.IsMatch(id, @"\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])\z"))

        {
            throw Error("标识用小写字母开头，最多 24 个小写字母、数字或下划线，不能用系统设备名。");
        }
        if (!Regex.IsMatch(version, @"\A[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z") ||
            Version.Parse(version).ToString() != version)

        {
            throw Error("请输入三段十进制版本号，每段最多五位且无多余前导零，例如 1.0.0。");
        }
    }

    public static Ag32IpPackage Revise(Ag32IpPackage source, string title, string version)
    {
        if (source.Layout is not { FormatVersion: 3, Binding: null } layout || layout.Version == version)

        {
            throw Error("请选择格式 3 的开放包并指定不同的新版本号。");
        }
        CheckIdentity(layout.Id, version);
        // 保留手写模块、驱动和自检原文，不对任意 Verilog 做参数或模块名的文本替换。
        return Ag32IpPackage.Parse(Manifest(layout with
        {
            Title = title,
            Version = version
        }),
            source.Verilog, source.Driver, source.Bench);
    }

    public static Ag32IpPackage Create(string template, string id, string title, string version, IReadOnlyList<int> defaults)
    {
        CheckIdentity(id, version);
        var basis = Ag32BuiltInIp.OpenTemplates().SingleOrDefault(p => p.Descriptor.Id == template)
            ?? throw Error("请选择开放 IP 模板。");
        var layout = basis.Layout!;
        if (defaults.Count != layout.Parameters.Length)
        {
            throw Error("模板参数数量不匹配。");
        }
        var core = basis.Verilog;
        for (int i = 0; i < defaults.Count; i++)
        {
            var p = layout.Parameters[i];
            if (defaults[i] < p.Minimum || defaults[i] > p.Maximum)
            {
                throw Error($"{p.Label} 范围为 {p.Minimum}–{p.Maximum}。");
            }
            core = Regex.Replace(core, $@"(\bparameter\s+{p.Name}\s*=\s*)[0-9]+",
                m => m.Groups[1].Value + defaults[i].ToString(CultureInfo.InvariantCulture));
        }
        string Rename(string text) => Regex.Replace(text, $@"\b{basis.Module}\b", "sx_open_" + id);
        var next = layout with
        {
            Id = id,
            Title = title,
            Version = version,
            Parameters = [.. layout.Parameters.Select((p, i) => p with { DefaultValue = defaults[i] })]
        };
        return Ag32IpPackage.Parse(Manifest(next), Rename(core), basis.Driver, Rename(basis.Bench!));
    }

    public static Ag32IpPackage RegisterBank(string id, string title, string version, int width, int rw, int wo, int ro)
    {
        CheckIdentity(id, version);
        if (width is < 1 or > 32 || rw is < 0 or > 8 || wo is < 0 or > 8 || ro is < 0 or > 8 ||
            rw + wo > 8 || rw + wo + ro == 0)

        {
            throw Error("位宽为 1–32 位。读写和只写合计最多 8 个，只读最多 8 个，至少保留一个寄存器。");
        }
        return Ag32RegisterTemplate.Generate(id, title, version, width, rw, wo, ro);
    }
}
