namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>部分 ARMCC 工程只带了该编译器的 CMSIS 头。仅为已逐文件核对的 Core(M) 提供配套 GCC 头。</summary>
internal static class LegacyMdkCmsis
{
    // 只归一化 CRLF，避免 Git 检出方式影响判断。不按版本字符串推测厂商是否改写过原文件。
    private static readonly (string File, string Hash)[] Required =
    [
        ("cmsis_compiler.h", "03AB80C426A8360EAAAD833AC816462A9F38CB2E4DBDC490914880AD071181FE"),
        ("cmsis_version.h", "C2570D56EE85D4F2EC0FB62F31D080D3CDDF3A015500A4ED5A006A571637B43C"),
        ("core_cm4.h", "53712D8AEFACAEBF3FAA2370BE8C7C6065328A974242F9E315FFC86B3EE852C5")
    ];

    internal static async Task<bool> NeedsGccHeaderAsync(string root, LegacyMdkInputs input, CancellationToken token)
    {
        if (!input.CpuFlags.Contains("-mcpu=cortex-m4"))
        {
            return false;
        }
        string? include = null;
        foreach (var directory in input.IncludeDirectories)
        {
            token.ThrowIfCancellationRequested();
            var prefix = directory == "." ? "" : directory + "/";
            if (File.Exists(PathBoundary.Resolve(root, prefix + "cmsis_gcc.h")))
            {
                return false;
            }
            if (!Required.Any(h => File.Exists(PathBoundary.Resolve(root, prefix + h.File))))
            {
                continue;
            }
            // 多个目录各带一部分 CMSIS 时，引号包含和 -I 的优先级可能不同，不能拼出另一套 Core。
            if (include != null)
            {
                return false;
            }
            include = prefix;
        }
        if (include == null)
        {
            return false;
        }
        foreach (var (file, hash) in Required)
        {
            const int limit = 256 * 1024;
            var path = PathBoundary.Resolve(root, include + file);
            if (!File.Exists(path) || new FileInfo(path).Length > limit)
            {
                return false;
            }
            var bytes = await BoundedFile.ReadAllBytesAsync(path, limit, "MDK_CMSIS", token);
            var normalized = Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
            if (Convert.ToHexString(SHA256.HashData(Encoding.Latin1.GetBytes(normalized))) != hash)
            {
                return false;
            }
        }
        return true;
    }

    // 旧 USMART 用 #ifndef 检测 typedef，会与 newlib 的 unsigned long 冲突。只在包含原头的瞬间屏蔽重复定义。
    internal static async Task<bool> NeedsStdintGuardAsync(string root, LegacyMdkInputs input, CancellationToken token)
    {
        if (!input.Sources.Any(file => Path.GetFileName(file).Equals("usmart_port.c", StringComparison.OrdinalIgnoreCase)))

        {
            return false;
        }
        foreach (var dir in input.IncludeDirectories)
        {
            var path = PathBoundary.Resolve(root, (dir == "." ? "" : dir + "/") + "USMART/usmart_port.h");
            if (!File.Exists(path))
            {
                continue;
            }
            var bytes = await BoundedFile.ReadAllBytesAsync(path, 256 * 1024, "MDK_HEADER", token);
            return Regex.IsMatch(Encoding.Latin1.GetString(bytes),
                @"(?m)^#ifndef\s+uint32_t\s+typedef\s+unsigned\s+char\s+uint8_t;\s+typedef\s+unsigned\s+short\s+int\s+uint16_t;\s+typedef\s+unsigned\s+int\s+uint32_t;\s+#endif[ \t]*\r?$");
        }
        return false;
    }

    internal const string StdintGuard = """
        file(CONFIGURE OUTPUT "${CMAKE_CURRENT_BINARY_DIR}/mdk-headers/USMART/usmart_port.h" CONTENT [=[
        #include <stdint.h>
        #pragma push_macro("uint32_t")
        #ifndef uint32_t
        #define uint32_t uint32_t
        #endif
        #include_next <USMART/usmart_port.h>
        #pragma pop_macro("uint32_t")
        ]=] @ONLY NEWLINE_STYLE UNIX)
        """;

    private static readonly Lazy<string> Script = new(() => Render("cmsis_gcc.h") + Render("CMSIS-LICENSE.txt"));
    internal static string CMake() => Script.Value;

    // GENERATE 只更新内容变化的文件。长括号阻止 CMake 变量替换，额外排除生成器表达式。
    private static string Render(string file)
    {
        using var stream = typeof(LegacyMdkCmsis).Assembly.GetManifestResourceStream("StudioX.Engine.MdkCmsis." + file)
            ?? throw new InvalidOperationException("缺少 MDK CMSIS 资源 " + file);
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
        if (text.Contains("]====]") || text.Contains("$<"))

        {
            throw new InvalidOperationException("MDK CMSIS 资源不能直接嵌入 CMake " + file);
        }
        return "file(GENERATE OUTPUT \"${CMAKE_CURRENT_BINARY_DIR}/mdk-cmsis/" + file + "\" CONTENT [====[" +
            text + "]====] NEWLINE_STYLE CRLF)\n";
    }
}
