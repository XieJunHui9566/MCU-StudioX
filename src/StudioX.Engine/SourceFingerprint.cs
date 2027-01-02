namespace StudioX.Engine;

using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using StudioX.Foundation;

/// <summary>按调用方的既有顺序追加 UTF-8 相对路径、零字节与文件摘要。调用方在后台执行整个批次。</summary>
internal static class SourceFingerprint
{
    internal const string ProjectFile = ".studiox/project.json";
    private const int BatchSize = 256;
    private const int BufferSize = 64 * 1024;

    // 路径逐层查链接也需要读盘。保留调用方的枚举顺序，把检查移到负责打开对应文件的线程。
    internal static string ComputeRelative(string root, IEnumerable<string> files, CancellationToken token,
        IncrementalHash? subset = null, string? prefix = null, Func<string, bool>? includeInSubset = null)
        => ComputeCore(files.Select(file => (file, file)), token, subset, prefix, includeInSubset, root);

    internal static string Compute(IEnumerable<(string Relative, string Path)> files, CancellationToken token,
        IncrementalHash? subset = null, string? prefix = null, Func<string, bool>? includeInSubset = null)
        => ComputeCore(files, token, subset, prefix, includeInSubset, null);

    private static string ComputeCore(IEnumerable<(string Relative, string Path)> files, CancellationToken token,
        IncrementalHash? subset, string? prefix, Func<string, bool>? includeInSubset, string? root)
    {
        string Resolve(string path) => root is null ? path : PathBoundary.Resolve(root, path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (prefix is not null)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(prefix));
        }
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        try
        {
            // 小工程直接读取，不物化整个可延迟枚举的路径序列。较大工程只缓存一批路径和固定长度摘要。
            var workers = BuildParallelism.FileWorkers;
            var remaining = 32;
            List<(string Relative, string Path)>? batch = null;
            foreach (var (relative, path) in files)
            {
                token.ThrowIfCancellationRequested();
                if (workers == 1 || remaining > 0)
                {
                    remaining--;
                    var inputs = AppendName(relative);
                    ReadDigest(Resolve(path), content, buffer, digest, token);
                    hash.AppendData(digest);
                    inputs?.AppendData(digest);
                    continue;
                }
                batch ??= new(BatchSize);
                batch.Add((relative, path));
                if (batch.Count == BatchSize)
                {
                    AppendBatch(batch);
                    batch.Clear();
                }
            }
            if (batch is { Count: > 0 })
            {
                AppendBatch(batch);
            }
            token.ThrowIfCancellationRequested();
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        IncrementalHash? AppendName(string relative)
        {
            // PIC 默认排除工程清单，CubeMX 只提取构建配置。回调及凭据累加只在调用线程上执行。
            var inputs = subset is not null && (includeInSubset?.Invoke(relative) ?? relative != ProjectFile) ? subset : null;
            var length = Encoding.UTF8.GetByteCount(relative);
            var name = length < buffer.Length ? buffer : new byte[length + 1];
            Encoding.UTF8.GetBytes(relative, name);
            name[length] = 0;
            hash.AppendData(name, 0, length + 1);
            inputs?.AppendData(name, 0, length + 1);
            return inputs;
        }

        void AppendBatch(List<(string Relative, string Path)> items)
        {
            var digests = new byte[items.Count * SHA256.HashSizeInBytes];
            var errors = new Exception?[items.Count];
            var next = -1;
            var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = BuildParallelism.FileWorkers };
            Parallel.For(0, Math.Min(items.Count, options.MaxDegreeOfParallelism), options, _ =>
            {
                using var reader = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var block = ArrayPool<byte>.Shared.Rent(BufferSize);
                try
                {
                    while (true)
                    {
                        var index = Interlocked.Increment(ref next);
                        if (index >= items.Count)
                        {
                            break;
                        }
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            ReadDigest(Resolve(items[index].Path), reader, block, digests.AsSpan(index * SHA256.HashSizeInBytes), token);
                        }
                        catch (Exception failure)
                        {
                            // 停止领取新文件，已领取的较早文件仍需完成。按输入顺序原样抛出首个错误。
                            errors[index] = failure;
                            Interlocked.Exchange(ref next, items.Count);
                            break;
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(block, clearArray: true);
                }
            });
            for (var i = 0; i < items.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var inputs = AppendName(items[i].Relative);
                if (errors[i] is { } failure)
                {
                    ExceptionDispatchInfo.Throw(failure);
                }
                var bytes = digests.AsSpan(i * SHA256.HashSizeInBytes, SHA256.HashSizeInBytes);
                hash.AppendData(bytes);
                inputs?.AppendData(bytes);
            }
        }
    }

    private static void ReadDigest(string path, IncrementalHash content, byte[] buffer, Span<byte> digest, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
        int count;
        while ((count = stream.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            content.AppendData(buffer, 0, count);
        }
        content.GetHashAndReset(digest);
    }
}
