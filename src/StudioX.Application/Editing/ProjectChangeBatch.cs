namespace StudioX.Application.Editing;

/// <summary>一次合并后的磁盘变化；溢出或手动刷新要求重新核对完整工作区。</summary>
public sealed record ProjectChangeBatch(string Directory, long Revision, IReadOnlyList<ProjectFileChange> Changes,
    bool RequiresRescan = false, string? Diagnostic = null)
{
    public bool NamesChanged => RequiresRescan || Changes.Any(change => change.Kind != ProjectFileChangeKind.Changed);
    public bool AnalysisChanged => NamesChanged || Changes.Any(change => ProjectChangePolicy.IsAnalysisInput(change.Path) ||
        change.PreviousPath is { } previous && ProjectChangePolicy.IsAnalysisInput(previous));

    /// <summary>工程命令占用期间合并同一监听会话的通知，保留结构变化及改名链的先后顺序。</summary>
    public ProjectChangeBatch Merge(ProjectChangeBatch next)
    {
        if (!Directory.Equals(next.Directory, StringComparison.OrdinalIgnoreCase) || Revision >= next.Revision)
        {
            throw new ArgumentException("只能合并同一工程的后续通知。", nameof(next));
        }
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var changes = new List<ProjectFileChange>();
        var diagnostic = Diagnostic ?? next.Diagnostic;
        if (Diagnostic is not null && next.Diagnostic is not null && Diagnostic != next.Diagnostic)
        {
            diagnostic = Diagnostic + Environment.NewLine + next.Diagnostic;
        }
        foreach (var change in Changes.Concat(next.Changes))
        {
            // 不跨越改名折叠增删。例如 a 改成 b 后又新建 a，两个文件必须分别核对。
            if (change.Kind == ProjectFileChangeKind.Renamed)
            {
                positions.Clear();
            }
            else if (positions.TryGetValue(change.Path, out var position))
            {
                if (change.Kind != ProjectFileChangeKind.Changed)
                {
                    changes[position] = change;
                }
                continue;
            }
            else
            {
                positions.Add(change.Path, changes.Count);
            }
            changes.Add(change);
        }
        if (changes.Count > ProjectChangeSession.MaximumChanges)
        {
            const string overflow = "工程命令期间积压的变化超过 2,048 项，已合并为完整重新核对。";
            if (diagnostic is null)
            {
                diagnostic = overflow;
            }
            else if (!diagnostic.Contains(overflow, StringComparison.Ordinal))
            {
                diagnostic += Environment.NewLine + overflow;
            }
            changes.RemoveAll(change => change.Kind != ProjectFileChangeKind.Renamed);
            if (changes.Count > ProjectChangeSession.MaximumChanges)
            {
                changes.Clear();
            }
            return new(Directory, next.Revision, changes, true, diagnostic);
        }
        return new(Directory, next.Revision, changes, RequiresRescan || next.RequiresRescan, diagnostic);
    }
}
