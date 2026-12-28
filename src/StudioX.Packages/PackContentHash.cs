namespace StudioX.Packages;

using System.Security.Cryptography;
using System.Text;
using StudioX.Foundation;

/// <summary>器件包、Zephyr 包和工程来源共用格式 1 的索引指纹。仅保留排序键，不拼接整份 UTF-16 和 UTF-8 文本。</summary>
public static class PackContentHash
{
    public static string Calculate(Dictionary<string, string> hashes, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var keys = hashes.Keys.ToArray();
        Array.Sort(keys, StringComparer.Ordinal);
        using var digest = SHA256.Create();
        using (var stream = new CryptoStream(Stream.Null, digest, CryptoStreamMode.Write))

        {
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096))
            {
                // 固定 LF 分隔，末行无换行。值按原格式小写化，文件名保留原始大小写。
                Span<char> lower = stackalloc char[64];
                for (var i = 0; i < keys.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var key = keys[i];
                    var value = hashes[key] ?? throw new StudioXException("PACK_HASH", "器件包索引包含空哈希值。");
                    if (i != 0)
                    {
                        writer.Write('\n');
                    }
                    writer.Write(key);
                    writer.Write('\t');
                    var count = value.AsSpan().ToLowerInvariant(lower);
                    if (count < 0)
                    {
                        writer.Write(value.ToLowerInvariant());
                    }
                    else
                    {
                        writer.Write(lower[..count]);
                    }
                }
            }
        }
        return Convert.ToHexStringLower(digest.Hash!);
    }
}
