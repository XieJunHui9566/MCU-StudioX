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
        var workers = BuildParallelism.FileWorkers;
        while (directories.Count != 0)
        {
            // 小工程和暂存目录保留原来的串行开销。已有大快照时可尽早并行检查。
            if (workers > 1 && directories.Count >= 4 && (capacity >= 512 || snapshot.Count >= 128))
            {
                snapshot.CaptureRemaining(directories, options, token, workers);
                break;
            }
            var current = directories.Pop();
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

    // 文件顺序与串行深度优先枚举保持一致。每个目录在独立列表中收集结果，主线程最后合并。
    private sealed class Folder(string directory, string prefix)
    {
        internal readonly List<(string Path, Entry Metadata)> Items = [];
        internal readonly List<Folder> Children = [];
        internal void Read(EnumerationOptions options, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            // 同一批目录可能排队等待其他线程，打开前再次拒绝已被替换为链接的目录。
            RejectLink(prefix, File.GetAttributes(directory));
            var children = new FileSystemEnumerable<(string Path, Entry Metadata)>(directory,
                (ref FileSystemEntry item) => ReadEntry(prefix, ref item), options);
            foreach (var (relative, metadata) in children)
            {
                token.ThrowIfCancellationRequested();
                Items.Add((relative, metadata));
                if ((metadata.Attributes & FileAttributes.Directory) != 0)

                {
                    Children.Add(new Folder(Path.Join(directory, relative.AsSpan(prefix.Length)), relative + "/"));
                }
            }
        }
    }

    private void CaptureRemaining(Stack<(string Directory, string Prefix)> directories, EnumerationOptions options,
        CancellationToken token, int workers)
    {
        var pending = directories.Select(item => new Folder(item.Directory, item.Prefix)).ToList();
        var stack = new Stack<Folder>(pending.AsEnumerable().Reverse());
        var count = entries.Count;
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token };
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (pending.Count == 1)
                {
                    pending[0].Read(options, token);
                }
                else
                {
                    Parallel.ForEach(pending, parallel, folder => folder.Read(options, token));
                }
            }
            catch (AggregateException error)
            {
                // 调用方需要原始错误码，不能把 PATH_LINK 和 I/O 失败改为聚合异常。
                token.ThrowIfCancellationRequested();
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
            }
            var next = new List<Folder>();
            foreach (var folder in pending)
            {
                count = checked(count + folder.Items.Count);
                next.AddRange(folder.Children);
            }
            pending = next;
        }
        token.ThrowIfCancellationRequested();
        entries.EnsureCapacity(count);
        while (stack.TryPop(out var current))
        {
            token.ThrowIfCancellationRequested();
            foreach (var (relative, metadata) in current.Items)
            {
                token.ThrowIfCancellationRequested();
                entries.Add(relative, metadata);
            }
            foreach (var child in current.Children)
            {
                stack.Push(child);
            }
        }
    }

    private static (string, Entry) ReadEntry(string prefix, ref FileSystemEntry item)
    {
        var path = string.Concat(prefix.AsSpan(), item.FileName);
        RejectLink(path, item.Attributes);
        return (path, Metadata(ref item));
    }

    private static Entry Metadata(ref FileSystemEntry item)
    {
        // Windows 在复制大量文件后可能延迟刷新目录的时间戳。目录本身的时间不能
        // 证明文件内容变化；路径集合、重解析点检查和文件元数据仍完整参与快照。
        return item.IsDirectory
            ? new Entry(0, 0, 0, item.Attributes)
            : new Entry(item.Length, item.LastWriteTimeUtc.UtcTicks, item.CreationTimeUtc.UtcTicks, item.Attributes);
    }

    // 复核时直接按名称比对原快照。仍逐层枚举包括空目录、隐藏文件在内的所有条目，
    // 不重新构造数万份路径和第二棵字典。不同目录的直接子项不可能重名，只需在各自目录中查重。
    internal bool MatchesDirectory(string root, CancellationToken token)
    {
        if (Count < 512)
        {
            return Matches(Capture(root, token, Count));
        }
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = BuildParallelism.FileWorkers, CancellationToken = token };
        var total = 1;
        List<string> pending = [""];
        while (pending.Count != 0)
        {
            var next = new List<string>();
            try
            {
                var result = Parallel.ForEach(pending, parallel, () => new HashSet<string>(ReferenceEqualityComparer.Instance),
                    (prefix, loop, seen) =>
                    {
                        seen.Clear();
                        var directory = prefix.Length == 0 ? root : Path.Join(root, prefix.AsSpan(0, prefix.Length - 1));
                        var attributes = File.GetAttributes(directory);
                        RejectLink(prefix, attributes);
                        if (prefix.Length == 0 && attributes != entries[""].Attributes)
                        {
                            loop.Stop();
                        }
                        var children = new FileSystemEnumerable<bool>(directory,
                            (ref FileSystemEntry item) => MatchEntry(prefix, ref item, seen, next), options);
                        foreach (var matched in children)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!matched)
                            {
                                loop.Stop();
                            }
                            if (loop.IsStopped)
                            {
                                break;
                            }
                        }
                        Interlocked.Add(ref total, seen.Count);
                        return seen;
                    }, _ =>
                    {
                    });
                if (!result.IsCompleted)
                {
                    return false;
                }
            }
            catch (AggregateException error)
            {
                token.ThrowIfCancellationRequested();
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
            }
            pending = next;
        }
        return total == Count;
    }

    private bool MatchEntry(string prefix, ref FileSystemEntry item, HashSet<string> seen, List<string> next)
    {
        var length = prefix.Length + item.FileName.Length;
        Span<char> path = length <= 512 ? stackalloc char[length] : new char[length];
        prefix.CopyTo(path);
        item.FileName.CopyTo(path[prefix.Length..]);
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            RejectLink(path.ToString(), item.Attributes);
        }
        var lookup = entries.GetAlternateLookup<ReadOnlySpan<char>>();
        if (!lookup.TryGetValue(path, out var key, out var entry) || !seen.Add(key) || entry != Metadata(ref item))

        {
            return false;
        }
        if (item.IsDirectory)
        {
            lock (next)
            {
                next.Add(key + "/");
            }
        }
        return true;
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
