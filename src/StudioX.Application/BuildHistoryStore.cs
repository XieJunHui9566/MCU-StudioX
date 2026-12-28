namespace StudioX.Application;

using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>每工程一个原子发布的历史文件。独立压缩符号表，重复构建即使时间不同也可共享同一份明细。</summary>
internal sealed class BuildHistoryStore(string dataDirectory)
{
    private const int Limit = 20;
    private const int Version = 2;
    private const int MaxSymbolBytes = 256 * 1024 * 1024;
    private static readonly JsonSerializerOptions Compact = new(JsonStore.Options) { WriteIndented = false };

    private sealed record Entry(BuildHistorySnapshot Snapshot, string? SymbolKey);
    private sealed record Archive(int FormatVersion, Entry[] Entries, Dictionary<string, byte[]> Symbols);

    // 读取列表时让反序列化器跳过旧版的逐行符号数组和新版的压缩字典。
    private sealed record Header(string Id, DateTimeOffset RecordedAtUtc, HeaderDetails Details)
    {
        internal BuildHistorySummary Summary => new(Id, RecordedAtUtc, Details.Project.Name, Details.SourceStamp);
    }
    private sealed record HeaderDetails(ProjectManifest Project, string SourceStamp);
    private sealed record IndexEntry(Header Snapshot);
    private sealed record Index(int FormatVersion, IndexEntry[] Entries);

    internal string PathFor(string project)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(project).ToUpperInvariant())));
        return PathBoundary.Resolve(dataDirectory, $"build-history/{id}.json");
    }

    private static FileStream Open(string path, out bool legacy)
    {
        // 读者持有旧文件句柄即可完成整次读取，不阻塞另一个窗口原子发布新文件。
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            var first = stream.ReadByte();
            if (first == 0xef && stream.ReadByte() == 0xbb && stream.ReadByte() == 0xbf)

            {
                first = stream.ReadByte();
            }
            while (first is ' ' or '\t' or '\r' or '\n')
            {
                first = stream.ReadByte();
            }
            stream.Position = 0;
            legacy = first == '[';
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static StudioXException Invalid() => new("BUILD_HISTORY_FORMAT", "构建历史格式或符号数据无效，保留原文件。");

    private static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token) where T : class =>
        await JsonSerializer.DeserializeAsync<T>(stream, JsonStore.Options, token).ConfigureAwait(false) ?? throw Invalid();

    internal async Task<IReadOnlyList<BuildHistorySummary>> SummariesAsync(string project, CancellationToken token)
    {
        var path = PathFor(project);
        if (!File.Exists(path))
        {
            return [];
        }
        using var stream = Open(path, out var legacy);
        if (legacy)
        {
            return (await ReadAsync<Header[]>(stream, token)).Select(row => row.Summary).ToArray();
        }
        var index = await ReadAsync<Index>(stream, token);
        if (index.FormatVersion != Version || index.Entries is not { Length: <= Limit })
        {
            throw Invalid();
        }
        return index.Entries.Select(entry => entry.Snapshot.Summary).ToArray();
    }

    internal async Task<IReadOnlyList<BuildHistorySnapshot>> LoadAsync(string project, string? first, string? second,
        CancellationToken token)
    {
        var path = PathFor(project);
        if (!File.Exists(path))
        {
            return [];
        }
        using var stream = Open(path, out var legacy);
        bool Selected(string id) => first is null || first == id || second == id;
        var result = new List<BuildHistorySnapshot>();
        if (legacy)
        {
            await foreach (var item in JsonSerializer.DeserializeAsyncEnumerable<BuildHistorySnapshot>(stream, JsonStore.Options, token))
            {
                if (item is null)
                {
                    throw Invalid();
                }
                if (Selected(item.Id))
                {
                    result.Add(item);
                }
            }
            return result;
        }
        var archive = await ReadArchiveAsync(stream, token);
        var tables = new Dictionary<string, IReadOnlyList<BuildContribution>>();
        foreach (var (snapshot, key) in archive.Entries)
        {
            if (!Selected(snapshot.Id))
            {
                continue;
            }
            token.ThrowIfCancellationRequested();
            if (key == null)
            {
                result.Add(snapshot);
                continue;
            }
            if (!tables.TryGetValue(key, out var symbols))
            {
                var data = archive.Symbols[key];
                // GZip 尾部记录原始长度。既检查上限也确认恰好解压至末尾，拒绝多余数据。
                var length = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(data.Length - 4));
                if (length is 0 or > MaxSymbolBytes)
                {
                    throw Invalid();
                }
                using var gzip = new GZipStream(new MemoryStream(data, false), CompressionMode.Decompress);
                var bytes = new byte[length];
                await gzip.ReadExactlyAsync(bytes, token);
                if (gzip.ReadByte() != -1)
                {
                    throw Invalid();
                }
                symbols = JsonSerializer.Deserialize<BuildContribution[]>(bytes, Compact) ?? throw Invalid();
                tables.Add(key, symbols);
            }
            result.Add(snapshot with
            {
                Details = snapshot.Details with
                {
                    Contributions = symbols
                }
            });
        }
        return result;
    }

    private static async Task<Archive> ReadArchiveAsync(Stream stream, CancellationToken token)
    {
        var archive = await ReadAsync<Archive>(stream, token);
        if (archive.FormatVersion != Version || archive.Entries is not { Length: <= Limit } ||
            archive.Symbols is not { Count: <= Limit })
        {
            throw Invalid();
        }
        foreach (var (key, bytes) in archive.Symbols)
        {
            token.ThrowIfCancellationRequested();
            if (bytes is not { Length: >= 18 } || key != Convert.ToHexString(SHA256.HashData(bytes)))
            {
                throw Invalid();
            }
        }
        var ids = new HashSet<string>();
        foreach (var entry in archive.Entries)
        {
            if (entry?.Snapshot?.Details?.Contributions is not { Count: 0 } || !ids.Add(entry.Snapshot.Id) ||
                entry.SymbolKey is { } key && !archive.Symbols.ContainsKey(key))
            {
                throw Invalid();
            }
        }
        return archive;
    }

    internal async Task AppendAsync(string project, BuildHistorySnapshot snapshot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = PathFor(project);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 进程内由服务排队。并行的另一个 IDE 不得基于旧索引覆盖刚刚添加的记录。
        using var writer = new FileStream(path + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1, FileOptions.DeleteOnClose);
        var entries = new List<Entry>();
        var tables = new Dictionary<string, byte[]>();
        if (File.Exists(path))
        {
            using var stream = Open(path, out var legacy);
            if (legacy)
            {
                // 旧格式只在新快照通过构建凭据检查后迁移。逐条转换，不同时持有二十份 MAP。
                await foreach (var old in JsonSerializer.DeserializeAsyncEnumerable<BuildHistorySnapshot>(stream, JsonStore.Options, token))
                {
                    if (old is null || entries.Count == Limit)
                    {
                        throw Invalid();
                    }
                    await AddAsync(old);
                }
            }
            else
            {
                var archive = await ReadArchiveAsync(stream, token);
                entries.AddRange(archive.Entries);
                tables = archive.Symbols;
            }
        }
        await AddAsync(snapshot);
        var kept = entries.TakeLast(Limit).ToArray();
        var used = kept.Select(item => item.SymbolKey).ToHashSet(StringComparer.Ordinal);
        foreach (var key in tables.Keys.Where(key => !used.Contains(key)).ToArray())
        {
            tables.Remove(key);
        }
        token.ThrowIfCancellationRequested();
        await JsonStore.WriteAsync(path, new Archive(Version, kept, tables), token);

        async Task AddAsync(BuildHistorySnapshot item)
        {
            token.ThrowIfCancellationRequested();
            if (item.Details?.Contributions is null || item.Memory is null || string.IsNullOrEmpty(item.Id) ||
                entries.Any(entry => entry.Snapshot.Id == item.Id))
            {
                throw Invalid();
            }
            var rows = item.Details.Contributions;
            string? key = null;
            if (rows.Count != 0)
            {
                using var output = new MemoryStream();
                await using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))

                {
                    await JsonSerializer.SerializeAsync(gzip, rows, Compact, token);
                }
                var encoded = output.GetBuffer().AsSpan(0, (int)output.Length);
                if (BinaryPrimitives.ReadUInt32LittleEndian(encoded[^4..]) > MaxSymbolBytes)

                {
                    throw new StudioXException("BUILD_HISTORY_SIZE", "单次构建的符号表超过 256 MiB，未改写历史。");
                }
                key = Convert.ToHexString(SHA256.HashData(encoded));
                if (!tables.ContainsKey(key))
                {
                    tables.Add(key, output.ToArray());
                }
            }
            entries.Add(new(item with
            {
                Details = item.Details with
                {
                    Contributions = []
                }
            }, key));
        }
    }
}
