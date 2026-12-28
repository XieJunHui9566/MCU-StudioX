namespace StudioX.Application.Editing;

/// <summary>单次快开会话的不可变文件名快照；筛选不再触碰磁盘，也不缓存文件内容。</summary>
public sealed class WorkspaceFileIndex
{
    private const int MaximumResults = 300;
    private readonly string[] paths;
    private readonly HashSet<string> knownPaths;

    // 最小堆的堆顶是当前最差的结果。最后按输入序号打破平局，保持原来稳定排序的顺序。
    private readonly record struct Rank(bool Prefix, string Path, int Index) : IComparable<Rank>
    {
        public int CompareTo(Rank other)
        {
            if (Prefix != other.Prefix)
            {
                return Prefix ? 1 : -1;
            }
            if (Path.Length != other.Path.Length)
            {
                return other.Path.Length.CompareTo(Path.Length);
            }
            var order = StringComparer.OrdinalIgnoreCase.Compare(other.Path, Path);
            return order != 0 ? order : other.Index.CompareTo(Index);
        }
    }

    internal WorkspaceFileIndex(string[] paths)
    {
        this.paths = paths;
        knownPaths = new(paths, StringComparer.OrdinalIgnoreCase);
    }
    internal IReadOnlyList<string> Paths => paths;
    public int Count => paths.Length;
    internal bool Contains(string path) => knownPaths.Contains(path);
    public Task<IReadOnlyList<string>> SearchAsync(string query, CancellationToken token = default)
        => Task.Run<IReadOnlyList<string>>(() =>
        {
            var matches = new PriorityQueue<string, Rank>(Math.Min(paths.Length, MaximumResults));
            for (var index = 0; index < paths.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var path = paths[index];
                if (!path.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var prefix = Path.GetFileName(path.AsSpan()).StartsWith(query, StringComparison.OrdinalIgnoreCase);
                var rank = new Rank(prefix, path, index);
                if (matches.Count < MaximumResults)
                {
                    matches.Enqueue(path, rank);
                }
                else
                {
                    matches.EnqueueDequeue(path, rank);
                }
            }
            var result = new string[matches.Count];
            while (matches.TryDequeue(out var selected, out _))
            {
                result[matches.Count] = selected;
            }
            token.ThrowIfCancellationRequested();
            return result;
        }, token);
}
