namespace StudioX.Engine;

using System.Text;
using System.Text.RegularExpressions;
using static Ag32SoftIpDesign;

// 只替换白名单标记，不执行模板语言，也不允许由包指定主机路径或外部命令。
internal static class Ag32IpTemplates
{
    internal static void Validate(Ag32IpPackage package)
    {
        var driver = package.Driver;
        var bench = package.Bench;
        if (package.Layout!.HasRegisterWindow)
        {
            if (string.IsNullOrWhiteSpace(driver) || Encoding.UTF8.GetByteCount(driver) > 8192)

            {
                throw Error("带寄存器的格式 3 包需要 1–8192 字节的 driver.h.in。");
            }
            _ = RenderDriver(package, "SX_check");
        }
        else if (driver != null)
        {
            throw Error("无寄存器的开放包请移除 driver.h.in。GPIO 访问函数将根据接线自动生成。");
        }
        if (string.IsNullOrWhiteSpace(bench) || Encoding.UTF8.GetByteCount(bench) > 16384 ||
            bench.IndexOfAny(['\x60', '\\', '\0']) >= 0 || bench.Contains("@StudioX", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(bench, @"\$(?!(?:display|fatal|finish|clog2)\b)"))

        {
            throw Error("格式 3 需要单模块 tb_ip 自检。自检必须包含断言和通过标志，禁止外部文件、宏或系统调用。");
        }
        // 忽略注释和普通字符串，避免把示例文字误当作断言、被测模块或完成标记。
        var code = Regex.Replace(bench, @"//[^\r\n]*|/\*[\s\S]*?\*/|""[^""\r\n]*""",
            m => m.Value == "\"STUDIOX_IP_PASS\"" ? m.Value : " ");
        if (!Regex.IsMatch(code, @"\A\s*module\s+tb_ip\s*;") || Regex.Matches(code, @"\b(?:module|endmodule)\b").Count != 2 ||
            !Regex.IsMatch(code, @"\bendmodule\s*\z") || code.Contains("/*") ||
            Regex.IsMatch(code, @"\b(?:import|export|bind|primitive|force|release)\b"))

        {
            throw Error("tb.v 必须是单个 tb_ip 模块，不能包含外部调用、强制驱动或未闭合的注释。");
        }
        if (!Regex.IsMatch(code, $@"\b{Regex.Escape(package.Module)}\b\s*(?:#|\w+\s*\()") ||
            !Regex.IsMatch(code, @"\$fatal\s*\(") || !Regex.IsMatch(code, @"\$finish\b") ||
            !Regex.IsMatch(code, @"\$display\s*\(\s*""STUDIOX_IP_PASS""\s*\)"))

        {
            throw Error($"tb.v 需要实例化 {package.Module}，包含 $fatal 断言、STUDIOX_IP_PASS 通过标志和 $finish。");
        }
        _ = Bench(package, package.Layout!.Defaults());
    }

    internal static string Bench(Ag32IpPackage package, Ag32IpSettings config)
    {
        var text = package.Bench!;
        var layout = package.Layout!;
        for (var i = 0; i < config.Values.Length; i++)

        {
            text = text.Replace("{{" + layout.Parameters[i].Name + "}}", config.Values[i].ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (text.Contains("{{"))
        {
            throw Error("自检模板引用未声明的参数。");
        }
        return "\x60timescale 1ns/1ps\n" + text;
    }

    // 驱动模板仅能组合已声明的访问器、常量和掩码。权限、名称与位域均在导入时检查。
    private static string RenderDriver(Ag32IpPackage package, string prefix)
    {
        var layout = package.Layout!;
        var methods = new HashSet<string> { "BASE", "IO", "Registers" };
        var output = new StringBuilder();
        foreach (var raw in package.Driver!.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Regex.Match(raw, @"\Astatic inline int \{\{ip\}\}_([A-Z][A-Za-z0-9]{0,31})\((void|uint32_t value|uint32_t \*value)\) \{ return \{\{(read|write):(\w+)\}\}\((value|[0-9]{1,10}u|\{\{mask:(\w+)\}\})\); \}\z");
            var reg = layout.Registers.FirstOrDefault(r => r.Name == m.Groups[4].Value);
            var read = m.Groups[3].Value == "read";
            var parameter = m.Groups[2].Value;
            var value = m.Groups[5].Value;
            if (!m.Success || reg == null || !methods.Add(m.Groups[1].Value) ||
                (read ? reg.Access == Ag32AhbAccess.WO : reg.Access == Ag32AhbAccess.RO) ||
                parameter != (read ? "uint32_t *value" : value == "value" ? "uint32_t value" : "void") ||
                read && value != "value")
            {
                throw Error("驱动模板的访问器、权限、签名或方法名无效。");
            }
            if (m.Groups[6].Success)
            {
                var field = m.Groups[6].Value;
                if (!reg.Fields.Any(f => f.Name == field))
                {
                    throw Error("驱动模板引用未知位域。");
                }
                value = $"{prefix}_MASK_{reg.Name}_{field}";
            }
            else if (value != "value" && (!uint.TryParse(value[..^1], out var number) ||
                number.ToString() + "u" != value || number > uint.MaxValue >> (32 - layout.MinimumBits(reg.Width))))

            {
                throw Error("驱动模板常量超出最小位宽或不是无符号十进制。");
            }
            var op = read ? "Read" : "Write";
            output.AppendLine($"static inline int {prefix}_{m.Groups[1].Value}({parameter}) {{ return {prefix}_{op}_{reg.Name}({value}); }}");
        }
        return output.ToString();
    }

    internal static void Driver(StringBuilder code, Ag32SoftIp ip)
    {
        var n = "SX_" + ip.Name;
        var layout = ip.Package!.Layout!;
        code.AppendLine($"#define {n}_BASE 0x{Ag32AhbMap.AddressHex(ip.Settings!.WindowOffset!.Value)}u");
        code.AppendLine($"#define {n}_WINDOW_BYTES {layout.WindowBytes}u");
        code.AppendLine("typedef struct {");
        var end = 0;
        foreach (var r in layout.Registers.OrderBy(r => r.Offset))
        {
            var offset = r.Offset!.Value;
            if (offset > end)
            {
                code.AppendLine($"    uint32_t _gap{end}[{(offset - end) / 4}];");
            }
            code.AppendLine($"    volatile {(r.Access == Ag32AhbAccess.RO ? "const " : "")}uint32_t {r.Name}; /* {r.Access} */");
            end = offset + 4;
        }
        code.AppendLine($"}} {n}_Registers;");
        code.AppendLine($"#define {n}_IO (({n}_Registers *){n}_BASE)");
        foreach (var r in layout.Registers)
        {
            code.AppendLine($"#define {n}_REL_{r.Name} 0x{r.Offset:X}u");
            code.AppendLine($"#define {n}_RESET_{r.Name} 0x{r.Reset:X8}u");
            foreach (var f in r.Fields)
            {
                code.AppendLine($"#define {n}_SHIFT_{r.Name}_{f.Name} {f.Lsb}u");
                code.AppendLine($"#define {n}_MASK_{r.Name}_{f.Name} 0x{Ag32IpLayout.FieldMask(f):X8}u");
            }
        }
        code.Append(RenderDriver(ip.Package, n));
    }
}
