namespace StudioX.Packages;

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using StudioX.Foundation;

/// <summary>两种包格式共用的归档上限、索引和原子写入，清单验证由各自的入口负责。</summary>
internal static class PackArchive
{
    internal const string HashIndex = "files.sha256.json";
    internal const int MaximumEntries = 10000;
    internal const long MaximumFileBytes = 64 * 1024 * 1024;
    internal const long MaximumPackBytes = 512 * 1024 * 1024;
    internal const long MaximumMetadataBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions IndexOptions = new(JsonStore.Options) { AllowDuplicateProperties = false };

    internal static async Task<Dictionary<string, string>> ReadIndexAsync(ZipArchiveEntry entry, ArchiveTransfer transfer,
        bool zephyr, CancellationToken token)
    {
        var code = zephyr ? "ZEPHYR_PACK_LIMIT" : "PACK_LIMIT";
        if (entry.Length is < 0 or > MaximumMetadataBytes)
        {
            throw new StudioXException(code, "哈希索引大小无效。");
        }
        await using var source = entry.Open();
        using var index = new MemoryStream((int)entry.Length);
        if (await transfer.CopyAsync(source, index, entry.Length, code, token, hash: null).ConfigureAwait(false) != entry.Length)
        {
            throw new StudioXException(code, "哈希索引与声明长度不一致。");
        }
        index.Position = 0;
        if (zephyr)
        {
            return await ZephyrPackJson.ReadAsync<Dictionary<string, string>>(index, token).ConfigureAwait(false);
        }
        return await ReadDeviceIndexAsync(index, token).ConfigureAwait(false);
    }

    internal static async Task<Dictionary<string, string>> ReadDeviceIndexAsync(Stream index, CancellationToken token)
        => await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(index, IndexOptions, token).ConfigureAwait(false)
            ?? throw new StudioXException("PACK_INDEX", "哈希索引无效。");

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5389", Justification = "Both importers preflight links, sizes and aliases. Resolve the destination again immediately before exclusive creation.")]
    internal static async Task ExtractAsync(ZipArchive zip, string payload, Dictionary<string, string> hashes,
        ArchiveTransfer transfer, bool zephyr, CancellationToken token)
    {
        var limitCode = zephyr ? "ZEPHYR_PACK_LIMIT" : "PACK_LIMIT";
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string? previousDirectory = null;
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.FullName == HashIndex)
            {
                continue;
            }
            if (!hashes.TryGetValue(entry.FullName, out var expected) || expected is not { Length: 64 } || !expected.All(Uri.IsHexDigit))
            {
                throw new StudioXException(zephyr ? "ZEPHYR_PACK_INDEX" : "PACK_INDEX", "缺少有效文件哈希：" + entry.FullName);
            }
            var path = PathBoundary.Resolve(payload, entry.FullName);
            var directory = Path.GetDirectoryName(path)!;
            if (directory != previousDirectory)
            {
                Directory.CreateDirectory(directory);
                previousDirectory = directory;
            }
            await using var source = entry.Open();
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
            var written = await transfer.CopyAsync(source, target, entry.Length, limitCode, token, hash).ConfigureAwait(false);
            if (written != entry.Length || !Convert.ToHexString(hash.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new StudioXException(zephyr ? "ZEPHYR_PACK_HASH" : "PACK_HASH", "包文件校验失败：" + entry.FullName);
            }
        }
    }

    internal static async Task WriteAsync(string root, IReadOnlyList<string> files, string output, bool zephyr, CancellationToken token)
    {
        var code = zephyr ? "ZEPHYR_PACK_LIMIT" : "PACK_LIMIT";
        if (files.Count is < 1 or >= MaximumEntries)
        {
            throw new StudioXException(zephyr ? "ZEPHYR_PACK_FORMAT" : code, "包文件数量超出限制。");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var temporary = output + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
                var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
                var transfer = new ArchiveTransfer();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long total = 0;
                foreach (var relative in files)
                {
                    token.ThrowIfCancellationRequested();
                    await using var source = File.OpenRead(PathBoundary.Resolve(root, relative));
                    var length = source.Length;
                    if (length > MaximumFileBytes || length > MaximumPackBytes - total ||
                        zephyr && relative == ZephyrPackValidator.ManifestFile && length > MaximumMetadataBytes)
                    {
                        throw new StudioXException(code, "包源文件或总量超出限制：" + relative);
                    }
                    // 索引只记录实际送入压缩流的字节，不能回退重读另一份文件内容。
                    await using var target = OpenEntry(zip, relative);
                    if (await transfer.CopyAsync(source, target, length, code, token, hash).ConfigureAwait(false) != length)
                    {
                        throw new StudioXException(code, "打包期间文件长度发生变化：" + relative);
                    }
                    total += length;
                    hashes.Add(relative, Convert.ToHexStringLower(hash.GetHashAndReset()));
                }
                token.ThrowIfCancellationRequested();
                await using var index = OpenEntry(zip, HashIndex);
                await JsonSerializer.SerializeAsync(index, hashes, JsonStore.Options, token).ConfigureAwait(false);
                // ZIP 写入流的位置按未压缩字节计，超限时丢弃整个临时包。
                if (index.Position > MaximumMetadataBytes || index.Position > MaximumPackBytes - total)
                {
                    throw new StudioXException(code, "包哈希索引或总量超出限制。");
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, output, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static Stream OpenEntry(ZipArchive zip, string name)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return entry.Open();
    }
}
