namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>兼容旧电阻屏驱动的 0/1 扫描接口，不改变共用的触摸状态或电容屏回调 ABI。</summary>
internal static class LegacyMdkTouch
{
    private const string Signature = @"(?m)^[ \t]*static\s+uint8_t\s+tp_scan\s*\(\s*uint8_t\s+mode\s*\)\s*";
    private const string Include = @"(?m)^[ \t]*#[ \t]*include[ \t]*""(?:\./)?((?:[a-zA-Z0-9_-]+/)*touch\.h)""[ \t]*$";
    private const string Conditional = @"(?m)^[ \t]*#[ \t]*(?:if|ifdef|ifndef|else|elif|undef)\b";

    internal static async Task<LegacyMdkSourceCopy?> FindAsync(string root, LegacyMdkInputs input, CancellationToken token)
    {
        if (input.Sources.Where(s => Path.GetFileName(s) == "touch.c").ToArray() is not [var source] ||
            input.Defines.Any(d => d.Split('=')[0] is "__TOUCH_H__" or "TP_PRES_DOWN" or "TP_CATH_PRES" or
                "tp_scan" or "tp_dev" or "_m_tp_dev" or "sta" or "scan" or "uint8_t" or "uint16_t"))
        {
            return null;
        }

        var text = await ReadAsync(root, source, token);
        if (!text.Contains("TP_PRES_DOWN") || text.Contains("\\\n"))
        {
            return null;
        }
        var unit = LegacyMdkAbsoluteData.WithoutComments(text);
        if (Regex.IsMatch(unit, Conditional) || Regex.Count(unit, @"\btp_scan\b") != 2 ||
            Regex.IsMatch(unit, @"(?m)^[ \t]*#[ \t]*define[ \t]+(?:TP_PRES_DOWN|TP_CATH_PRES|tp_dev|sta|scan|uint8_t|uint16_t)\b") ||
            !Regex.IsMatch(unit, @"(?m)^[ \t]*_m_tp_dev\s+tp_dev\s*=\s*\{\s*tp_init\s*,\s*tp_scan\s*,\s*tp_adjust\s*,"))
        {
            return null;
        }

        // 引号包含先搜索源文件目录。只有实际命中的同目录头文件才能确认状态位和回调宽度。
        if (Regex.Matches(unit, Include) is not [var include])
        {
            return null;
        }
        var name = include.Groups[1].Value;
        var header = Path.ChangeExtension(source, ".h");
        if (header != name && !header.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var folder = source[..(source.LastIndexOf('/') + 1)];
        var resolved = input.IncludeDirectories.Select(d => d == "." ? name : d + "/" + name)
            .Prepend(folder + name).FirstOrDefault(p => File.Exists(PathBoundary.Resolve(root, p)));
        if (!header.Equals(resolved, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var declarations = LegacyMdkAbsoluteData.WithoutComments(await ReadAsync(root, header, token));
        if (Regex.Count(declarations, Conditional) != 1 ||
            !Regex.IsMatch(declarations, @"(?m)^[ \t]*#ifndef[ \t]+__TOUCH_H__\s+#define[ \t]+__TOUCH_H__[ \t]*$") ||
            Regex.Count(declarations, @"\bTP_PRES_DOWN\b") != 1 ||
            !Regex.IsMatch(declarations, @"(?m)^[ \t]*#define[ \t]+TP_PRES_DOWN[ \t]+0x8000[uU]?[ \t]*$") ||
            !Regex.IsMatch(declarations, @"(?m)^[ \t]*#define[ \t]+TP_CATH_PRES[ \t]+0x4000[uU]?[ \t]*$") ||
            !Regex.IsMatch(declarations, Signature + ";") || Regex.Count(declarations, @"\btp_scan\b") != 1 ||
            !Regex.IsMatch(declarations,
                @"\btypedef\s+struct\s*\{\s*uint8_t\s*\(\s*\*init\)\(void\);\s*uint8_t\s*\(\s*\*scan\)\(uint8_t\);\s*" +
                @"void\s*\(\s*\*adjust\)\(void\);\s*uint16_t\s+x\[CT_MAX_TOUCH\];\s*uint16_t\s+y\[CT_MAX_TOUCH\];\s*" +
                @"uint16_t\s+sta\s*;[^{}#]*\}\s*_m_tp_dev\s*;\s*extern\s+_m_tp_dev\s+tp_dev\s*;",
                RegexOptions.NonBacktracking))
        {
            return null;
        }

        // 只接受一个具有按下、松开两条路径的静态扫描函数。其他返回约定和已修复的版本不干预。
        var function = Regex.Match(unit, Signature + @"\{");
        if (!function.Success)
        {
            return null;
        }
        var start = function.Index + function.Length;
        var end = start;
        var depth = 1;
        for (; end < unit.Length; end++)
        {
            if (unit[end] is '#' or '"' or '\'')
            {
                return null;
            }
            if (unit[end] == '{')
            {
                depth++;
            }
            if (unit[end] == '}' && --depth == 0)
            {
                break;
            }
        }
        if (depth != 0)
        {
            return null;
        }
        var body = unit[start..end];
        if (Regex.Count(body, @"\breturn\b") != 1 ||
            !Regex.IsMatch(body, @"\btp_dev\.sta\s*=\s*TP_PRES_DOWN\s*\|\s*TP_CATH_PRES\s*;") ||
            !Regex.IsMatch(body, @"\btp_dev\.sta\s*&=\s*~TP_PRES_DOWN\s*;"))
        {
            return null;
        }
        var result = Regex.Match(body, @"(?m)^[ \t]*return\s+(tp_dev\.sta\s*&\s*TP_PRES_DOWN)\s*;\s*\z");
        if (!result.Success)
        {
            return null;
        }
        var expression = result.Groups[1];
        var offset = start + expression.Index;
        // b15 的 0x8000 直接窄化为 uint8_t 会恒为零。保留表达式原字节，只在窄化前判非零。
        return new(source, Convert.ToHexStringLower(SHA256.HashData(Encoding.Latin1.GetBytes(text))),
            [new(offset, 0, "("), new(offset + expression.Length, 0, ") != 0")]);
    }

    private static async Task<string> ReadAsync(string root, string relative, CancellationToken token)
    {
        const int limit = 128 * 1024;
        var path = PathBoundary.Resolve(root, relative);
        if (new FileInfo(path) is not { Exists: true, Length: <= limit })
        {
            return "";
        }
        var bytes = await BoundedFile.ReadAllBytesAsync(path, limit, "MDK_TOUCH", token);
        return bytes.AsSpan().Contains((byte)0) ? "" : Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n");
    }
}
