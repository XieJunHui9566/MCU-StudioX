namespace StudioX.Application.Editing;

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudioX.Foundation;

/// <summary>保存和批量修改前记录文本；有限保留，恢复只生成编辑计划。</summary>
public sealed class LocalHistoryService(string dataDirectory)
{
    private readonly string root = Path.Combine(dataDirectory, "local-history");
    private readonly SemaphoreSlim gate = new(1, 1);
    private const int MaximumHistoryBytes = 32 * 1024 * 1024;
    private VerifiedEntry? lastVerified;

    private sealed record VerifiedEntry(string File, string TextHash, byte[] FileHash);

    private static string Hash(string text)
    {
        if (text.Length < 4096)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }
        // 按字符块编码，保证代理项跨块时的结果与整串 UTF-8 编码相同。
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            var encoder = Encoding.UTF8.GetEncoder();
            var remaining = text.AsSpan();
            while (!remaining.IsEmpty)
            {
                encoder.Convert(remaining, buffer, true, out var chars, out var bytes, out _);
                hash.AppendData(buffer, 0, bytes);
                remaining = remaining[chars..];
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private string DirectoryFor(string project, string path)
    {
        _ = PathBoundary.Resolve(project, path);
        return Path.Combine(root, Hash(Path.GetFullPath(project).ToUpperInvariant()), Hash(path.Replace('\\', '/').ToUpperInvariant()));
    }
    public async Task CaptureAsync(string project, string path, string text, string reason, CancellationToken token = default)
    {
        if (text.Length > 4 * 1024 * 1024)
        {
            throw new StudioXException("HISTORY_SIZE", "文本超过本地历史大小限制，未修改原文件。");
        }
        var directory = DirectoryFor(project, path);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var folder = Directory.CreateDirectory(directory);
            var latest = folder.EnumerateFiles("*.json").MaxBy(file => file.Name, StringComparer.Ordinal);
            var hash = Hash(text);
            if (latest is not null && await IsDuplicateAsync(latest.FullName, path, hash, text, token).ConfigureAwait(false))
            {
                return;
            }
            var id = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfffffff") + "-" + Guid.NewGuid().ToString("N");
            await JsonStore.WriteAsync(Path.Combine(directory, id + ".json"), new LocalHistoryEntry(id, path, DateTimeOffset.UtcNow, reason, hash, text), token).ConfigureAwait(false);
            long size = 0;
            var count = 0;
            foreach (var item in folder.EnumerateFiles("*.json").OrderByDescending(file => file.Name, StringComparer.Ordinal))
            {
                size += item.Length;
                if (++count > 50 || size > MaximumHistoryBytes)
                {
                    item.Delete();
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> IsDuplicateAsync(string file, string path, string hash, string text, CancellationToken token)
    {
        await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        if (input.Length > MaximumHistoryBytes)
        {
            throw new StudioXException("HISTORY_SIZE", "历史文件过大。");
        }
        // 只记录最近一次校验的指纹，不保留正文。即使长度与时间戳未变，也要重新核对磁盘内容。
        if (lastVerified is { } previous && previous.File == file && previous.TextHash == hash)
        {
            var current = await SHA256.HashDataAsync(input, token).ConfigureAwait(false);
            if (current.AsSpan().SequenceEqual(previous.FileHash))
            {
                return true;
            }
            input.Position = 0;
        }
        var entry = await JsonSerializer.DeserializeAsync<LocalHistoryEntry>(input, JsonStore.Options, token).ConfigureAwait(false)
            ?? throw new StudioXException("JSON_EMPTY", $"文件没有有效内容：{file}");
        // 最新记录的声明哈希与内容不一致时仍要保留本次快照。历史列表与恢复继续逐项报错。
        if (entry.Hash != hash || !string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase) || entry.Text != text)
        {
            return false;
        }
        input.Position = 0;
        lastVerified = new(file, hash, await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
        return true;
    }

    public async Task<IReadOnlyList<LocalHistoryEntry>> ListAsync(string project, string path, CancellationToken token = default)
    {
        var directory = DirectoryFor(project, path);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var result = new List<LocalHistoryEntry>();
            if (!Directory.Exists(directory))
            {
                return result;
            }
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.json").OrderByDescending(item => item.Name, StringComparer.Ordinal).Take(50))
            {
                if (file.Length > MaximumHistoryBytes)
                {
                    throw new StudioXException("HISTORY_SIZE", "历史文件过大。");
                }
                var entry = await JsonStore.ReadAsync<LocalHistoryEntry>(file.FullName, token).ConfigureAwait(false);
                if (!entry.Path.Equals(path, StringComparison.OrdinalIgnoreCase) || Hash(entry.Text) != entry.Hash)
                {
                    throw new StudioXException("HISTORY_HASH", "本地历史内容校验失败，未应用。");
                }
                result.Add(entry);
            }
            return result;
        }
        finally
        {
            gate.Release();
        }
    }
    public static WorkspaceFileChange RestorePlan(WorkspaceBufferSnapshot buffer, LocalHistoryEntry entry)
    {
        if (!buffer.Source.RelativePath.Equals(entry.Path, StringComparison.OrdinalIgnoreCase) || Hash(entry.Text) != entry.Hash)
        {
            throw new StudioXException("HISTORY_TARGET", "历史版本不属于当前文件或已损坏。");
        }
        return new(buffer.Source, buffer.Text, entry.Text, [new(0, buffer.Text.Length, entry.Text)], true);
    }
}
