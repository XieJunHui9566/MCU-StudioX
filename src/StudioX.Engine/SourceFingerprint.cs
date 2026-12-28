namespace StudioX.Engine;

using System.Buffers;
using System.Security.Cryptography;
using System.Text;

/// <summary>按调用方的既有顺序追加 UTF-8 相对路径、零字节与文件摘要。调用方在后台执行整个批次。</summary>
internal static class SourceFingerprint
{
    internal const string ProjectFile = ".studiox/project.json";

    internal static string Compute(IEnumerable<(string Relative, string Path)> files, CancellationToken token,
        IncrementalHash? subset = null, string? prefix = null, Func<string, bool>? includeInSubset = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (prefix is not null)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(prefix));
        }
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        try
        {
            foreach (var (relative, path) in files)
            {
                token.ThrowIfCancellationRequested();
                // PIC 默认排除工程清单，CubeMX 只提取构建配置。两种凭据共享文件读取和内容摘要。
                var inputs = subset is not null && (includeInSubset?.Invoke(relative) ?? relative != ProjectFile) ? subset : null;
                var length = Encoding.UTF8.GetByteCount(relative);
                var name = length < buffer.Length ? buffer : new byte[length + 1];
                Encoding.UTF8.GetBytes(relative, name);
                name[length] = 0;
                hash.AppendData(name, 0, length + 1);
                inputs?.AppendData(name, 0, length + 1);

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
                int count;
                while ((count = stream.Read(buffer)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    content.AppendData(buffer, 0, count);
                }
                content.GetHashAndReset(digest);
                hash.AppendData(digest);
                inputs?.AppendData(digest);
            }
            token.ThrowIfCancellationRequested();
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
