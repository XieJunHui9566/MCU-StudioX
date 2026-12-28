namespace StudioX.Packages;

using System.IO.Compression;
using System.Security.Cryptography;
using StudioX.Foundation;
using static StudioX.Packages.PackArchive;

/// <summary>完整哈希验证后原子导入；不执行芯片包中的任何代码。</summary>
public sealed partial class PackRepository(string rootDirectory)
{
    private readonly SemaphoreSlim importGate = new(1, 1);
    public string RootDirectory { get; } = Path.GetFullPath(rootDirectory);

    public async Task<InstalledPack> ImportAsync(string archivePath, CancellationToken cancellationToken = default)
    {
        await importGate.WaitAsync(cancellationToken);
        var staging = "";
        try
        {
            PackFileTree.RejectLinkedAncestors(RootDirectory);
            staging = PathBoundary.Resolve(RootDirectory, ".import-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            var payload = Directory.CreateDirectory(Path.Combine(staging, "payload")).FullName;
            await using var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count is < 2 or > MaximumEntries)
            {
                throw new StudioXException("PACK_LIMIT", "芯片包文件数量超出限制。");
            }
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PathBoundary.Resolve(payload, entry.FullName);
                if (!paths.Add(entry.FullName))
                {
                    throw new StudioXException("PACK_DUPLICATE_PATH", "芯片包路径重复或大小写冲突。");
                }
                if ((entry.ExternalAttributes >> 16 & 0xf000) is 0xa000 or 0x4000 ||
                    (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                {
                    throw new StudioXException("PACK_LINK", "芯片包不接受符号链接。");
                }
                if (entry.Length < 0 || entry.Length > MaximumFileBytes || entry.Length > MaximumPackBytes - total)
                {
                    throw new StudioXException("PACK_LIMIT", "芯片包大小超出限制。");
                }
                total += entry.Length;
            }
            var indexEntry = zip.GetEntry(HashIndex) ?? throw new StudioXException("PACK_FORMAT", "缺少 StudioX 格式 1 哈希索引；旧芯片包不兼容。");
            var transfer = new ArchiveTransfer();
            var hashes = await PackArchive.ReadIndexAsync(indexEntry, transfer, zephyr: false, cancellationToken);
            if (hashes.Count != zip.Entries.Count - 1 || !hashes.ContainsKey("manifest.json") || hashes.ContainsKey(HashIndex))
            {
                throw new StudioXException("PACK_INDEX", "哈希索引与文件集合不一致。");
            }
            await PackArchive.ExtractAsync(zip, payload, hashes, transfer, zephyr: false, cancellationToken).ConfigureAwait(false);
            var manifest = await JsonStore.ReadAsync<PackManifest>(Path.Combine(payload, "manifest.json"), cancellationToken);
            PackValidator.Validate(manifest, payload);
            var contentHash = PackContentHash.Calculate(hashes, cancellationToken);
            var finalDirectory = PathBoundary.Resolve(RootDirectory, $"{manifest.Id}/{manifest.Version}");
            if (Directory.Exists(finalDirectory))
            {
                var installed = await OpenAsync(finalDirectory, cancellationToken);
                if (installed.ContentHash != contentHash)
                {
                    throw new StudioXException("PACK_VERSION_CONFLICT", "同 ID 和版本已有不同内容，不能覆盖。");
                }
                return installed;
            }
            await JsonStore.WriteAsync(Path.Combine(staging, "installation.json"), new Installation(1, contentHash), cancellationToken);
            await JsonStore.WriteAsync(Path.Combine(staging, HashIndex), hashes, cancellationToken);
            Directory.CreateDirectory(Path.GetDirectoryName(finalDirectory)!);
            cancellationToken.ThrowIfCancellationRequested();
            await DirectoryMoves.MoveAsync(staging, finalDirectory, cancellationToken);
            staging = "";
            return new InstalledPack(manifest, Path.Combine(finalDirectory, "payload"), contentHash);
        }
        finally
        {
            try
            {
                if (staging.Length > 0 && Directory.Exists(staging))
                {
                    _ = PackFileTree.EnumerateFiles(staging, CancellationToken.None);
                    Directory.Delete(staging, recursive: true);
                }
            }
            finally
            {
                // 清理失败保留原始诊断，同时释放门闩，避免后续导入永久等待。
                importGate.Release();
            }
        }
    }

    public async Task<IReadOnlyList<InstalledPack>> ListAsync(CancellationToken cancellationToken = default)
    {
        PackFileTree.RejectLinkedAncestors(RootDirectory);
        if (!Directory.Exists(RootDirectory))
        {
            return [];
        }
        var result = new List<InstalledPack>();
        foreach (var id in Directory.EnumerateDirectories(RootDirectory).Where(p => !Path.GetFileName(p).StartsWith('.')))
        {
            _ = PathBoundary.Resolve(RootDirectory, Path.GetFileName(id));
            foreach (var version in Directory.EnumerateDirectories(id))
            {
                result.Add(await OpenAsync(version, cancellationToken));
            }
        }
        return result.OrderBy(p => p.Manifest.Id, StringComparer.Ordinal).ThenBy(p => p.Manifest.Version, StringComparer.Ordinal).ToArray();
    }

    private static async Task<InstalledPack> OpenAsync(string directory, CancellationToken cancellationToken)
    {
        var (pack, hashes) = await ReadCatalogEntryAsync(directory, cancellationToken);
        var root = pack.RootDirectory;
        if (PackFileTree.EnumerateFiles(root, cancellationToken).Count != hashes.Count)
        {
            throw new StudioXException("PACK_HASH", "已安装芯片包的内容索引发生变化。");
        }
        foreach (var (relative, expected) in hashes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var source = File.OpenRead(PathBoundary.Resolve(root, relative));
            if (!Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new StudioXException("PACK_HASH", $"已安装芯片包发生变化：{relative}");
            }
        }
        PackValidator.Validate(pack.Manifest, root);
        return pack;
    }

    private sealed record Installation(int FormatVersion, string ContentHash);
}
