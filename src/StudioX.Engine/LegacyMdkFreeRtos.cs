namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>只在已确认同版本、同内核和同调用约定的情况下，用官方 GCC 端口替换原版 RVDS 端口。</summary>
internal sealed class LegacyMdkFreeRtos
{
    private const string Port = "portable/RVDS/ARM_CM4F/port.c";
    private const string Destination = "${CMAKE_CURRENT_BINARY_DIR}/mdk-freertos";
    private readonly string source;
    private readonly string include;

    private LegacyMdkFreeRtos(string source, string include) => (this.source, this.include) = (source, include);

    // 仅规范化换行。常见教程复制了内核版本号后继续修改端口或调度器，不能只按名称或版本字符串选择。
    private static readonly (string File, string Hash)[] Required =
    [
        (Port, "38DC7DDB160281341B890BADABCC2CC073E371F406F1947E5DED9EDD9FDDD476"),
        ("portable/RVDS/ARM_CM4F/portmacro.h", "F7964D6980DDB7850E6DCE9B6459C7175FC9495BEC3103DEDC391A0024E8274F"),
        ("tasks.c", "12F5DB8B954FB0C380DABB6DE3A272FE1B4BD84EBE4DA49F5FB60EC75524EB1F"),
        ("list.c", "F6872BED8DBD82521A73C09637CDABD16FC125970A66E8B455EC3737EA4A18B3"),
        ("queue.c", "44B23207C59DE82AAA848CFB97B23A05605FC05CC9985B881A83CA2CCC5C76A7"),
        ("include/FreeRTOS.h", "8D03D0ED43B852A5A136DF0D844645302A43BA2D47AD1B91AEE4DAF6D95B0642"),
        ("include/task.h", "F6809520C1B362626326E74B51FDE977E6763589A3CE85857896F2E43E0970E8"),
        ("include/portable.h", "BF9C8835D2EF05349E08E065250529FE651E6D6E216B37E0C2880306F73D6000"),
        ("include/projdefs.h", "AEDE04DE56D052A7E505FA86A4B4BD9A4382C5CCEBE28E9C7EB1F9B7E3F6938E"),
        ("include/deprecated_definitions.h", "C6A0CB6229E9326E36797585299AFDDAF3A92F5EC82A4D83A91430B49F4D5ACB")
    ];

    internal static async Task<LegacyMdkFreeRtos?> FindAsync(string root, LegacyMdkInputs input, CancellationToken token,
        IReadOnlyList<string>? vectors = null)
    {
        if (!input.CpuFlags.Contains("-mcpu=cortex-m4") || !input.CpuFlags.Contains("-mthumb") ||
            !input.CpuFlags.Contains("-mfpu=fpv4-sp-d16") || !input.CpuFlags.Contains("-mfloat-abi=hard") ||
            vectors is not { Count: >= 16 } || vectors[11] != "SVC_Handler" || vectors[14] != "PendSV_Handler" ||
            vectors[15] != "SysTick_Handler")
        {
            return null;
        }

        static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
        if (input.Sources.Where(s => Same(Path.GetFileName(s), "port.c")).ToArray() is not [var source] ||
            !(Same(source, Port) || source.EndsWith("/" + Port, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        var prefix = source[..^Port.Length];
        var folder = source[..^"/port.c".Length];
        var directories = input.IncludeDirectories;
        if (directories.Where(dir => Same(dir, folder)).ToArray() is not [var include] ||
            !directories.Contains(prefix + "include", StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        // 禁止混用第二个内核、头文件遮蔽、多个配置或另一个端口。保留工程原 -I 顺序与 FreeRTOSConfig.h。
        foreach (var (file, hash) in Required)
        {
            token.ThrowIfCancellationRequested();
            var path = prefix + file;
            if (file.EndsWith(".c", StringComparison.Ordinal))
            {
                if (input.Sources.Where(s => Same(Path.GetFileName(s), Path.GetFileName(file))).ToArray() is not [var selected] ||
                    !Same(path, selected))
                {
                    return null;
                }
            }
            else if (!Same(UniqueHeader(Path.GetFileName(file)), path))
            {
                return null;
            }
            var text = await ReadAsync(root, path, token);
            if (text == null || Convert.ToHexString(SHA256.HashData(Encoding.Latin1.GetBytes(text))) != hash)
            {
                return null;
            }
        }
        var config = UniqueHeader("FreeRTOSConfig.h");
        if (config.Length == 0 || await ReadAsync(root, config, token) is not { } settings || !CompatibleSettings(settings))

        {
            return null;
        }
        return new(source, include);

        string UniqueHeader(string name)
        {
            var result = "";
            foreach (var dir in directories)
            {
                var candidate = dir == "." ? name : dir + "/" + name;
                if (!File.Exists(PathBoundary.Resolve(root, candidate)))
                {
                    continue;
                }
                if (result.Length != 0)
                {
                    return "";
                }
                result = candidate;
            }
            return result;
        }
    }

    private static async Task<string?> ReadAsync(string root, string relative, CancellationToken token)
    {
        const int limit = 512 * 1024;
        var path = PathBoundary.Resolve(root, relative);
        if (new FileInfo(path) is not { Exists: true, Length: <= limit })
        {
            return null;
        }
        var bytes = await BoundedFile.ReadAllBytesAsync(path, limit, "MDK_FREERTOS", token);
        return Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    internal static bool CompatibleSettings(string text)
    {
        // SysTick 既可以直接绑定，也可以由用户中断服务转发给内核。保留原路由，不额外定义别名。
        var content = Regex.Replace(text, @"/\*.*?\*/|//[^\n]*", " ", RegexOptions.Singleline | RegexOptions.NonBacktracking);
        return Maps("vPortSVCHandler", "SVC_Handler") && Maps("xPortPendSVHandler", "PendSV_Handler") &&
               Maps("xPortSysTickHandler", "SysTick_Handler", optional: true);

        bool Maps(string key, string expected, bool optional = false)
        {
            var matches = Regex.Matches(content, @"^[ \t]*#[ \t]*(define|undef)[ \t]+" + key + @"\b(.*)$", RegexOptions.Multiline);
            return matches.Count == 0 && optional || matches.Count == 1 && matches[0].Groups[1].Value == "define" &&
                matches[0].Groups[2].Value.Trim() == expected;
        }
    }

    // 头文件中的条件编译可能改变中断绑定。链接后还要验证向量不会进入弱定义的默认死循环。
    internal const string LinkChecks = "\n" + """
        ASSERT(SVC_Handler != __sx_mdk_default_handler, "FreeRTOS SVC vector not connected")
        ASSERT(PendSV_Handler != __sx_mdk_default_handler, "FreeRTOS PendSV vector not connected")
        ASSERT(SysTick_Handler != __sx_mdk_default_handler, "FreeRTOS SysTick vector not connected")
        """;

    internal string Render(ref string inputs, ref string includes)
    {
        inputs = Replace(inputs, source, Destination + "/port.c");
        includes = Replace(includes, include, Destination);
        return Script.Value;

        static string Replace(string list, string path, string replacement)
        {
            var quoted = "\"${SX_ROOT}/" + path + "\"";
            if (!list.Contains(quoted, StringComparison.Ordinal))

            {
                throw new StudioXException("MDK_FREERTOS", $"未找到待替换的 FreeRTOS 端口路径 {path}。");
            }
            return list.Replace(quoted, "\"" + replacement + "\"", StringComparison.Ordinal);
        }
    }

    private static readonly Lazy<string> Script = new(() => Resource("port.c") + Resource("portmacro.h") + Resource("LICENSE.md"));
    private static string Resource(string file)
    {
        using var stream = typeof(LegacyMdkFreeRtos).Assembly.GetManifestResourceStream("StudioX.Engine.MdkFreeRtos." + file)
            ?? throw new InvalidOperationException("缺少 FreeRTOS GCC 端口资源 " + file);
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
        if (text.Contains("]====]") || text.Contains("$<"))

        {
            throw new InvalidOperationException("FreeRTOS 资源不能直接嵌入 CMake " + file);
        }
        var newline = file == "LICENSE.md" ? "UNIX" : "CRLF";
        return "file(GENERATE OUTPUT \"" + Destination + "/" + file + "\" CONTENT [====[" +
            text + "]====] NEWLINE_STYLE " + newline + ")\n";
    }
}
