namespace StudioX.Packages;

using StudioX.Foundation;

/// <summary>从 Zephyr 专用清单和资源生成带 SHA-256 索引的 .mcupack。</summary>
public static class ZephyrPackArchiveWriter
{
    public static async Task WriteAsync(string sourceDirectory, string destination, CancellationToken token = default)
    {
        var root = Path.GetFullPath(sourceDirectory);
        ZephyrPackFileTree.RejectLinkedAncestors(root);
        var manifestPath = PathBoundary.Resolve(root, ZephyrPackValidator.ManifestFile);
        await using var manifestStream = File.OpenRead(manifestPath);
        if (manifestStream.Length > PackArchive.MaximumMetadataBytes)
        {
            throw new StudioXException("ZEPHYR_PACK_LIMIT", "Zephyr 包清单过大。");
        }
        var manifest = await ZephyrPackJson.ReadAsync<ZephyrPackManifest>(manifestStream, token);
        ZephyrPackValidator.Validate(manifest, root);
        var files = ZephyrPackFileTree.Enumerate(root, token);
        if (files.Contains(ZephyrPackValidator.HashIndex, StringComparer.OrdinalIgnoreCase) ||
            files.Contains("manifest.json", StringComparer.OrdinalIgnoreCase))
        {
            throw new StudioXException("ZEPHYR_PACK_FORMAT", "Zephyr 包源目录包含保留文件。");
        }
        var output = Path.GetFullPath(destination);
        if (!output.EndsWith(".mcupack", StringComparison.OrdinalIgnoreCase) ||
            output.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new StudioXException("ZEPHYR_PACK_OUTPUT", "Zephyr 包输出必须是源目录外的 .mcupack 文件。");
        }
        await PackArchive.WriteAsync(root, files, output, zephyr: true, token);
    }
}
