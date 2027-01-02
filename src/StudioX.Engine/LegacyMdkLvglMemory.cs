namespace StudioX.Engine;

using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>只报告可确定的 LVGL 8 固定堆与 MDK 绝对地址池的配置重叠，不猜测运行期分配顺序。</summary>
internal static class LegacyMdkLvglMemory
{
    internal static async Task<(string? Warning, LegacyMdkLvglHeap? Heap)> ResolveAsync(string root, LegacyMdkInputs input, LegacyMdkAbsoluteData[] sources,
        CancellationToken token)
    {
        if (!sources.Any(s => s.Ranges.Length > 0 || s.SingleArrays.Length > 0))
        {
            return default;
        }
        const string suffix = "src/misc/lv_mem.c";
        var units = input.Sources.Where(s => s.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
            s.EndsWith("/" + suffix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (units is not [var unit] || input.Defines.Any(d => d.Split('=', 2)[0] is
            "LV_CONF_PATH" or "LV_CONF_SKIP" or "CONFIG_LV_CONF_SKIP" or "LV_CONF_H" or "LV_CONF_INTERNAL_H" or
            "LV_CONF_KCONFIG_EXTERNAL_INCLUDE" or "LV_MEM_CUSTOM" or "LV_MEM_SIZE" or "LV_MEM_ADR"))
        {
            return default;
        }

        // 确认目标确实选用了此内存后端，并按双引号包含顺序取第一份配置。目录中的闲置副本不能作为依据。
        var prefix = unit[..^suffix.Length] + "src";
        var implementation = await Read(unit);
        if (!implementation.Contains("#include \"lv_mem.h\"") ||
            !implementation.Contains("lv_tlsf_create_with_pool((void *)LV_MEM_ADR, LV_MEM_SIZE)") ||
            !(await Read(prefix + "/misc/lv_mem.h")).Contains("#include \"../lv_conf_internal.h\""))
        {
            return default;
        }
        var loader = await Read(prefix + "/lv_conf_internal.h");
        if (!loader.Contains("#if __has_include(\"lv_conf.h\")") || !loader.Contains("#include \"lv_conf.h\""))
        {
            return default;
        }
        foreach (var directory in input.IncludeDirectories.Prepend(prefix))
        {
            token.ThrowIfCancellationRequested();
            var file = directory == "." ? "lv_conf.h" : directory + "/lv_conf.h";
            if (!File.Exists(PathBoundary.Resolve(root, file)))
            {
                continue;
            }
            var config = await Read(file);
            if (Parse(config) is not { } heap)
            {
                return default;
            }
            foreach (var source in sources)
            {
                var message = $"{file} 的 LVGL 固定堆 0x{heap.Start:X8}–0x{heap.End - 1:X8} 与 {source.Source} 的";
                foreach (var (origin, table) in source.Ranges)
                {
                    if (heap.End <= origin || heap.Start > table &&
                        !await LegacyMdkLvglHeap.InTableAsync(root, source.Source, origin, table, heap.Start, token))
                    {
                        continue;
                    }
                    if (heap.Start == origin && await LegacyMdkLvglHeap.TryPlaceAsync(root, input, sources, unit,
                            origin, table, (uint)(heap.End - heap.Start), token) is { } placed)

                    {
                        return (null, placed);
                    }
                    return (message + $"内存池 0x{origin:X8}–0x{table - 1:X8} 或管理表（起始 0x{table:X8}）重叠。" +
                        "请调整 LV_MEM_ADR 或 LV_MEM_SIZE，避开内存池及其管理表。", null);
                }
                foreach (var (origin, bytes) in source.SingleArrays)
                {
                    var end = (ulong)origin + bytes;
                    if (heap.Start < end && heap.End > origin)

                    {
                        return (message + $"固定数组 0x{origin:X8}–0x{end - 1:X8} 重叠。请核对 LV_MEM_ADR 和 LV_MEM_SIZE。", null);
                    }
                }
            }
            return default;
        }
        return default;

        async Task<string> Read(string file) =>
            LegacyMdkAbsoluteData.WithoutComments(await LegacyMdkLvgl.ReadAsync(root, file, token));
    }

    private static (uint Start, ulong End)? Parse(string config)
    {
        // 限定启用的官方模板前缀，遇到自定义条件、重定义或表达式时不替用户执行预处理。
        var lines = Regex.Replace(config, @"[ \t]+", " ").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines is not ["#if 1", "#ifndef LV_CONF_H", "#define LV_CONF_H", ..] ||
            Regex.Count(config, @"(?m)^[ \t]*#[ \t]*(?:define|undef)[ \t]+LV_MEM_(?:CUSTOM|SIZE|ADR)\b") != 3)
        {
            return null;
        }
        var i = 3;
        while (i < lines.Length && (lines[i] == "#include <stdint.h>" || lines[i].StartsWith("#define LV_COLOR_", StringComparison.Ordinal)))
        {
            i++;
        }
        const string sizePrefix = "#define LV_MEM_SIZE ";
        const string addrPrefix = "#define LV_MEM_ADR ";
        if (i + 3 >= lines.Length || lines[i] != "#define LV_MEM_CUSTOM 0" || lines[i + 1] != "#if LV_MEM_CUSTOM == 0" ||
            !lines[i + 2].StartsWith(sizePrefix, StringComparison.Ordinal) || !lines[i + 3].StartsWith(addrPrefix, StringComparison.Ordinal))
        {
            return null;
        }
        var size = LegacyMdkAbsoluteData.ConstantBytes(lines[i + 2][sizePrefix.Length..]);
        var start = LegacyMdkAbsoluteData.ConstantBytes(lines[i + 3][addrPrefix.Length..]);
        var end = (ulong)start + size;
        return start == 0 || size == 0 || end > 0x100000000UL ? null : (start, end);
    }
}
