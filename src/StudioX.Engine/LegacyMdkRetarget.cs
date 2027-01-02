namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>兼容旧 ARMCC 的无半主机退出空钩子。保留所有 GCC 类型诊断和原始串口实现。</summary>
internal sealed record LegacyMdkRetarget(string Source, int Offset, string Hash)
{
    // 只识别完整的旧重定向模板。已有返回类型、额外语句、其它标识符或重复引用均交回 GCC。
    private static readonly Regex Stub = new(
        @"(?m)^[ \t]*#[ \t]*pragma[ \t]+import[ \t]*\([ \t]*__use_no_semihosting[ \t]*\)[ \t]*\n" +
        @"\s*struct\s+__FILE\s*\{\s*int\s+handle\s*;\s*\}\s*;\s*FILE\s+__stdout\s*;\s*" +
        @"(?<hook>_sys_exit)\s*\(\s*int\s+x\s*\)\s*\{\s*(?:x\s*=\s*x\s*;\s*)?\}",
        RegexOptions.NonBacktracking);

    internal static async Task<LegacyMdkRetarget?> FindAsync(string root, LegacyMdkInputs input, CancellationToken token)
    {
        const int limit = 256 * 1024;
        LegacyMdkRetarget? result = null;
        foreach (var source in input.Sources)
        {
            token.ThrowIfCancellationRequested();
            // 仅检查常用的串口和系统调用单元，避免每次核对固件时都读取整套 SDK。
            if (Path.GetFileName(source).ToLowerInvariant() is not
                ("usart.c" or "uart.c" or "retarget.c" or "syscalls.c" or "stdio.c" or "fputc.c"))
            {
                continue;
            }
            var path = PathBoundary.Resolve(root, source);
            if (new FileInfo(path) is not { Exists: true, Length: <= limit })
            {
                continue;
            }
            var bytes = await BoundedFile.ReadAllBytesAsync(path, limit, "MDK_RETARGET", token);
            if (bytes.AsSpan().IndexOf("__use_no_semihosting"u8) < 0 || bytes.AsSpan().IndexOf("_sys_exit"u8) < 0 ||
                bytes.AsSpan().Contains((byte)0))
            {
                continue;
            }
            // 用 Latin1 一字节对应一个下标。只对匹配副本遮盖注释，原 GBK/UTF-8 字节由 CMake 读取。
            var text = Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n");
            if (text.Contains("\\\n"))
            {
                continue;
            }
            var clean = Regex.Replace(text, @"/\*.*?\*/|//[^\n]*", m => new string(' ', m.Length),
                RegexOptions.Singleline | RegexOptions.NonBacktracking);
            var match = Stub.Match(clean);
            if (!match.Success || Regex.Count(clean, @"\b_sys_exit\b") != 1)
            {
                continue;
            }
            if (result != null)
            {
                return null;
            }
            result = new(source, match.Groups["hook"].Index,
                Convert.ToHexStringLower(SHA256.HashData(Encoding.Latin1.GetBytes(text))));
        }
        return result;
    }

    internal string Render(ref string inputs) =>
        new LegacyMdkSourceCopy(Source, Hash, [new(Offset, 0, "void ")]).Render(ref inputs, "mdk-retarget.c");
}
