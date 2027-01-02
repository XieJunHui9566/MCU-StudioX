using System.Text;
using StudioX.Engine;

internal static class LegacyMdkRetargetChecks
{
    internal static async Task RunAsync(string root, LegacyMdkInputs input)
    {
        const string source = "串口 驱动/retarget.c";
        const string stub = """
            // 老工程注释 ]=] ${UNTRUSTED} @UNTRUSTED@
            #if 1
            #pragma import(__use_no_semihosting)
            struct __FILE { int handle; };
            FILE __stdout;
            // 避免半主机 _sys_exit
            _sys_exit(int x)
            {
                x = x;
            }
            int fputc(int ch, FILE *f) { return ch; }
            #endif
            """;
        var path = Path.Combine(root, source);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var target = input with
        {
            Sources = [source]
        };
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        var transform = await Find(stub) ?? throw new InvalidOperationException("Old retarget stub not recognized.");
        var original = encoding.GetBytes(stub.ReplaceLineEndings("\r\n"));
        var normalized = encoding.GetBytes(stub.ReplaceLineEndings("\n"));
        var inputs = "\"${SX_ROOT}/main.c\"\n    \"${SX_ROOT}/" + source + "\"";
        var script = transform.Render(ref inputs);
        var current = await File.ReadAllBytesAsync(path);
        if (transform.Source != source || transform.Offset != normalized.AsSpan().IndexOf("_sys_exit(int x)"u8) ||
            !original.SequenceEqual(current) || !script.Contains(transform.Hash) ||
            !script.Contains("[=[void ]=]") || !script.Contains("INCLUDE_DIRECTORIES") ||
            script.Contains("UNTRUSTED") || script.Contains("-Wno") || !inputs.Contains("mdk-retarget.c") ||
            !inputs.Contains("main.c") || inputs.Contains(source))

        {
            throw new InvalidOperationException("Unsafe source, byte offset, include directory or diagnostic handling.");
        }

        foreach (var other in new[]
        {
            stub.Replace("x = x;", "cleanup(x);"), stub.Replace("x = x;", "return x;"),
            stub.Replace("_sys_exit(int", "int _sys_exit(int"), stub.Replace("_sys_exit(int", "void _sys_exit(int"),
            stub.Replace("int x", "long x"), stub.Replace("#pragma", "// #pragma"),
            stub.Replace("import(__use_no_semihosting)", "import(other)"), "/*\n" + stub + "\n*/",
            stub + "\nvoid f(void) { _sys_exit(0); }"
        })

        {
            if (await Find(other) != null)
            {
                throw new InvalidOperationException("Unexpected retarget conversion.");
            }
        }
        Console.WriteLine("PASS ARMCC implicit exit hook, GBK byte offsets and non-empty or typed hook guards.");

        async Task<LegacyMdkRetarget?> Find(string text)
        {
            await File.WriteAllBytesAsync(path, encoding.GetBytes(text.ReplaceLineEndings("\r\n")));
            return await LegacyMdkRetarget.FindAsync(root, target, default);
        }
    }
}
