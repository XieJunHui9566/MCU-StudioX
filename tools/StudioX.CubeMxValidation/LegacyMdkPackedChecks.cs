using System.Security.Cryptography;
using System.Text;
using StudioX.Engine;

internal static class LegacyMdkPackedChecks
{
    internal static async Task RunAsync(string root)
    {
        const string directory = "packed-test";
        const string main = directory + "/main.c";
        const string source = directory + "/APP/frame.c";
        const string name = "APP/frame.h";
        var header = Path.Combine(root, directory, name);
        Directory.CreateDirectory(Path.GetDirectoryName(header)!);
        var input = new LegacyMdkInputs(main, "startup.s", [main, source], ["Other", directory], [], [], 0, 0, 0, 0);
        const string include = "#include \"./APP/frame.h\"\n";
        await File.WriteAllTextAsync(Path.Combine(root, main), include);
        await File.WriteAllTextAsync(Path.Combine(root, source), include);
        const string declaration = "typedef __packed struct\r\n{\r\n unsigned marker;\r\n unsigned char type;\r\n} Frame;\r\n";
        const string text = "/* \xD6\xD0\xCE\xC4 ]=] @UNTRUSTED@ */\r\n" + declaration;
        var conversion = (await Find(text)).Single();
        string units = "\"${SX_ROOT}/packed-test/main.c\"\n    \"${SX_ROOT}/packed-test/APP/frame.c\"";
        var includes = "\"${SX_ROOT}/Other\"\n    \"${SX_ROOT}/packed-test\"";
        var script = conversion.Render(ref units, ref includes);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.Latin1.GetBytes(text.Replace("\r\n", "\n"))));
        if (!script.Contains(hash) || !script.Contains("typedef struct __packed") || !script.Contains("#line 1") ||
            script.Contains("UNTRUSTED") || !script.Contains("mdk-packed/APP/frame.h") ||
            !units.Contains("mdk-packed/main.c") || !units.Contains("${SX_ROOT}/packed-test/APP/frame.c") ||
            !includes.Contains("${SX_ROOT}/Other\"\n    \"${CMAKE_CURRENT_BINARY_DIR}/mdk-packed\"\n    \"${SX_ROOT}/packed-test\"") ||
            !File.ReadAllBytes(header).SequenceEqual(Encoding.Latin1.GetBytes(text)))

        {
            throw new InvalidOperationException("MDK packed type conversion changed search order, source encoding or diagnostics.");
        }
        await File.WriteAllTextAsync(Path.Combine(root, main), "int main(void) { return 0; }");
        units = "\"${SX_ROOT}/packed-test/main.c\"";
        (await Find(text)).Single().Render(ref units, ref includes);
        if (units.Contains("mdk-packed"))
        {
            throw new InvalidOperationException("Unrelated source redirected to MDK packed copy.");
        }
        foreach (var mismatch in new[] { "/*\n" + declaration + "*/", "#define __packed\n" + text,
            declaration.Replace("struct", "union"), declaration.Replace("struct", "struct Tagged"),
            declaration.Replace("unsigned marker;", "#if FLAG\n unsigned marker;\n#endif") })

        {
            if ((await Find(mismatch)).Length != 0)

            {
                throw new InvalidOperationException("Unverified packed declaration was converted.");
            }
        }
        await File.WriteAllTextAsync(Path.Combine(root, source), "#include \"other.h\"\n");
        if ((await Find(text)).Length != 0)
        {
            throw new InvalidOperationException("Unused MDK packed header was converted.");
        }

        async Task<LegacyMdkPacked[]> Find(string content)
        {
            await File.WriteAllBytesAsync(header, Encoding.Latin1.GetBytes(content));
            return await LegacyMdkPacked.FindAsync(root, input, CancellationToken.None);
        }
    }
}
