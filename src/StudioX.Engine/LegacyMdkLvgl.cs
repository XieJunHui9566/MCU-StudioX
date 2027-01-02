namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;
using Edit = LegacyMdkSourceCopy.Edit;

/// <summary>只为使用已核对内核的 LVGL 8 工程修正 C 接口，不向其他源文件注入头文件或放宽诊断。</summary>
internal sealed record LegacyMdkLvgl(string Headers, LegacyMdkSourceCopy[] Copies)
{
    internal static async Task<LegacyMdkLvgl?> FindAsync(string root, LegacyMdkInputs input, CancellationToken token)
    {
        const string tick = "src/hal/lv_hal_tick.c";
        if (input.Sources.Where(s => s.EndsWith("/" + tick, StringComparison.OrdinalIgnoreCase)).ToArray() is not [var timer])

        {
            return null;
        }
        var prefix = timer[..^tick.Length];
        var config = LegacyMdkAbsoluteData.WithoutComments(await ReadAsync(root, prefix + "lv_conf.h", token));
        var header = new StringBuilder();
        var copies = new List<LegacyMdkSourceCopy>();
        if (!input.Defines.Any(d => d.Split('=')[0] is "LV_TICK_CUSTOM" or "LV_CONF_PATH" or "LV_CONF_SKIP") &&
            Regex.IsMatch(config, @"(?m)^\s*#define\s+LV_TICK_CUSTOM\s+1\s*$") &&
            Regex.IsMatch(config, @"(?m)^\s*#define\s+LV_TICK_CUSTOM_INCLUDE\s+""FreeRTOS\.h""") &&
            Regex.IsMatch(config, @"(?m)^\s*#define\s+LV_TICK_CUSTOM_SYS_TIME_EXPR\s+\(xTaskGetTickCount\(\)\)"))

        {
            Include("${SX_ROOT}/" + timer, "-includeFreeRTOS.h;-includetask.h");
        }

        var tree = await ReadAsync(root, prefix + "src/core/lv_obj_tree.h", token);
        var indexIsInt = tree.Contains("lv_obj_get_child(const struct _lv_obj_t * obj, int32_t id);", StringComparison.Ordinal);
        var canUseZero = !input.Defines.Any(d => d.Split('=')[0] == "NULL");
        foreach (var source in input.Sources)
        {
            var png = source.Equals(prefix + "src/extra/libs/png/lv_png.c", StringComparison.OrdinalIgnoreCase);
            if (!png && (source.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(source).StartsWith("lv_", StringComparison.OrdinalIgnoreCase) ||
                !source.EndsWith(".c", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            var text = await ReadAsync(root, source, token);
            var clean = LegacyMdkAbsoluteData.WithoutComments(text);
            var changes = new List<Edit>();
            if (png)
            {
                var api = await ReadAsync(root, prefix + "src/extra/libs/png/lodepng.h", token);
                if (api.Contains("unsigned lodepng_decode32(unsigned char** out, unsigned* w, unsigned* h,") &&
                    clean.Contains("#include \"lodepng.h\"") && clean.Contains("lodepng_decode32(&img_data, &png_width, &png_height,"))
                {
                    // 维度的局部变量必须与解码器的输出指针类型一致，不能用指针强转规避别名规则。
                    foreach (Match match in Regex.Matches(clean, @"(?m)^[ \t]*(uint32_t)[ \t]+png_(?:width|height)[ \t]*;"))

                    {
                        changes.Add(new(match.Groups[1].Index, 8, "unsigned"));
                    }
                }
            }
            else if (canUseZero && !Regex.IsMatch(clean, @"(?m)^[ \t]*#\s*(?:define|undef)\s+NULL\b"))
            {
                // ARMCC 示例用 NULL 表示第 0 项。GCC 的 (void*)0 在整数参数和字段中不合法。
                // 仅转换已核对的整型索引，以及两个字符串后以 NULL 结尾的 C 初始化行。
                // 0 也是 C 的空指针常量。绝不全局重定义 NULL 或替换可变参数中的指针。
                if (indexIsInt)

                {
                    foreach (Match match in Regex.Matches(clean,
                                            @"(?m)^[ \t]*[a-zA-Z_][^""'\n;]*?\blv_obj_get_child\([ \t]*[\w.\[\]>-]+,[ \t]*(NULL)[ \t]*\)",
                                            RegexOptions.NonBacktracking))

                    {
                        changes.Add(new(match.Groups[1].Index, 4, "0"));
                    }
                }
                foreach (Match match in Regex.Matches(clean,
                    @"(?m)^[ \t]*\{[ \t]*""[^""\n]*""[ \t]*,[ \t]*""[^""\n]*""[ \t]*,[ \t]*(NULL)[ \t]*\},?[ \t]*$",
                    RegexOptions.NonBacktracking))

                {
                    changes.Add(new(match.Groups[1].Index, 4, "0"));
                }
            }

            var path = "${SX_ROOT}/" + source;
            if (changes.Count > 0)
            {
                path = "${CMAKE_CURRENT_BINARY_DIR}/" + Name(copies.Count);
                copies.Add(new(source, Convert.ToHexStringLower(SHA256.HashData(Encoding.Latin1.GetBytes(text))),
                    [.. changes.OrderBy(c => c.Start)]));
            }
            // 只对确实调用多种数学函数的表达式补头，避免把 log 日志函数或字符串当成数学 API。
            if (!png && !clean.Contains("math.h", StringComparison.Ordinal) &&
                Regex.Matches(clean, @"(?m)^[ \t]*\*?[A-Za-z_]\w*[ \t]*=[ \t]*((?:pow|sin|cos|tan|log10|sqrt)f?)\s*\(")
                    .Select(m => m.Groups[1].Value).Distinct().Skip(1).Any())
            {
                Include(path, "-includemath.h");
            }
        }
        return header.Length == 0 && copies.Count == 0 ? null : new(header.ToString(), [.. copies]);

        void Include(string path, string options) =>
            header.AppendLine("set_property(SOURCE \"" + path + "\" APPEND PROPERTY COMPILE_OPTIONS \"" + options + "\")");
    }

    internal string Render(ref string inputs)
    {
        var result = new StringBuilder(Headers);
        for (var i = 0; i < Copies.Length; i++)
        {
            result.Append(Copies[i].Render(ref inputs, Name(i)));
        }
        return result.ToString();
    }

    private static string Name(int index) => $"mdk-lvgl-{index}.c";

    internal static async Task<string> ReadAsync(string root, string source, CancellationToken token)
    {
        var path = PathBoundary.Resolve(root, source);
        const int limit = 256 * 1024;
        if (new FileInfo(path) is not { Exists: true, Length: <= limit })
        {
            return "";
        }
        var bytes = await BoundedFile.ReadAllBytesAsync(path, limit, "MDK_LVGL", token);
        return bytes.AsSpan().Contains((byte)0) ? "" : Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n");
    }
}
