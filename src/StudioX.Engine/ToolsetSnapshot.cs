namespace StudioX.Engine;

using System.IO.Enumeration;
using StudioX.Foundation;

/// <summary>一次目录枚举取得整棵树的元数据，避免每次构建重新读取数 GB 工具内容。</summary>
internal sealed class ToolsetSnapshot
{
    private readonly Dictionary<string, Entry> entries;

    private ToolsetSnapshot(int capacity) => entries = new(capacity, StringComparer.Ordinal);

    public int Count => entries.Count;

    public bool ContainsFile(string relative) => entries.TryGetValue(relative, out var entry) &&
        (entry.Attributes & FileAttributes.Directory) == 0;

    public IEnumerable<string> Files => entries.Where(pair => !pair.Value.Attributes.HasFlag(FileAttributes.Directory)).Select(pair => pair.Key);

    public static ToolsetSnapshot Capture(string root, CancellationToken token, int capacity = 0)
    {
        var snapshot = new ToolsetSnapshot(capacity);
        var directories = new Stack<(string Directory, string Prefix)>();
        var rootInfo = new DirectoryInfo(root);
        var rootAttributes = rootInfo.Attributes;
        RejectLink("", rootAttributes);
        snapshot.entries.Add("", new(0, 0, 0, rootAttributes));
        directories.Push((rootInfo.FullName, ""));
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
        while (directories.TryPop(out var current))
        {
            token.ThrowIfCancellationRequested();
            // 直接取枚举项的名称和属性，不为每个头文件构造 FileInfo 和多份绝对路径。
            var children = new FileSystemEnumerable<(string Path, Entry Metadata)>(current.Directory,
                (ref FileSystemEntry item) => ReadEntry(current.Prefix, ref item), options);
            foreach (var (relative, metadata) in children)
            {
                token.ThrowIfCancellationRequested();
                snapshot.entries.Add(relative, metadata);
                if ((metadata.Attributes & FileAttributes.Directory) != 0)
                {
                    directories.Push((Path.Join(current.Directory, relative.AsSpan(current.Prefix.Length)), relative + "/"));
                }
            }
        }
        return snapshot;
    }

    private static (string, Entry) ReadEntry(string prefix, ref FileSystemEntry item)
    {
        var path = string.Concat(prefix.AsSpan(), item.FileName);
        var attributes = item.Attributes;
        RejectLink(path, attributes);
        // Windows 在复制大量文件后可能延迟刷新目录的时间戳。目录本身的时间不能
        // 证明文件内容变化；路径集合、重解析点检查和文件元数据仍完整参与快照。
        var entry = item.IsDirectory
            ? new Entry(0, 0, 0, attributes)
            : new Entry(item.Length, item.LastWriteTimeUtc.UtcTicks, item.CreationTimeUtc.UtcTicks, attributes);
        return (path, entry);
    }

    private static void RejectLink(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new StudioXException("PATH_LINK", "工具目录不能包含符号链接或重解析点：" + path);
        }
    }

    public bool Matches(ToolsetSnapshot other) => entries.Count == other.entries.Count &&
        entries.All(pair => other.entries.TryGetValue(pair.Key, out var entry) && entry == pair.Value);

    internal IReadOnlyDictionary<string, VerifiedToolFile> VerifiedFiles(IReadOnlyDictionary<string, string> hashes)
    {
        var files = new Dictionary<string, VerifiedToolFile>(hashes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (path, hash) in hashes)
        {
            var entry = entries[path];
            files.Add(path, new(hash, entry.Length, entry.LastWriteUtcTicks, entry.CreationUtcTicks));
        }
        return files;
    }

    public string? FirstDifference(ToolsetSnapshot other)
    {
        foreach (var (path, entry) in entries)
        {
            if (!other.entries.TryGetValue(path, out var current) || current != entry)
            {
                return path;
            }
        }
        return other.entries.Keys.FirstOrDefault(path => !entries.ContainsKey(path));
    }

    private readonly record struct Entry(long Length, long LastWriteUtcTicks, long CreationUtcTicks, FileAttributes Attributes);
}
