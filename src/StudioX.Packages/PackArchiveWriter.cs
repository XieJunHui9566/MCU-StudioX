namespace StudioX.Packages;

using System.Text.Json;
using StudioX.Foundation;

public static class PackArchiveWriter
{
    public static async Task WriteAsync(string sourceDirectory, string destination, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(sourceDirectory);
        PackFileTree.RejectLinkedAncestors(root);
        var manifestPath = PathBoundary.Resolve(root, "manifest.json");
        await using var manifestStream = File.OpenRead(manifestPath);
        if (manifestStream.Length > PackArchive.MaximumFileBytes)
        {
            throw new StudioXException("PACK_LIMIT", "芯片包清单过大。");
        }
        var manifest = await JsonSerializer.DeserializeAsync<PackManifest>(manifestStream, JsonStore.Options, cancellationToken)
            ?? throw new StudioXException("JSON_EMPTY", $"文件没有有效内容：{manifestPath}");
        PackValidator.Validate(manifest, root);
        var files = PackFileTree.EnumerateFiles(root, cancellationToken)
            .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
        if (files.Contains(PackArchive.HashIndex, StringComparer.OrdinalIgnoreCase))
        {
            throw new StudioXException("PACK_INDEX", "文件索引由打包器生成，源目录不应包含索引。");
        }
        var output = Path.GetFullPath(destination);
        if (output.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new StudioXException("PACK_OUTPUT", "输出包不能放进源目录。");
        }
        await PackArchive.WriteAsync(root, files, output, zephyr: false, cancellationToken);
    }
}
