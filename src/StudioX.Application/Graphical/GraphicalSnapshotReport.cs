namespace StudioX.Application;

/// <summary>磁盘快照与当前工程的对比。仅统计原先有实际内容的保留区。</summary>
public sealed record GraphicalSnapshotReport(string Id, DateTimeOffset Created, int Files, int Preserved, int AtRisk,
    IReadOnlyList<string> Warnings, IReadOnlyList<GraphicalSnapshotChange> Changes)
{
    public GraphicalSnapshotGit? Git
    {
        get; init;
    }
    public GraphicalSnapshotGit? CurrentGit
    {
        get; init;
    }
    public string? GitWarning
    {
        get; init;
    }
    public bool? GitChanged => Git == null || CurrentGit == null ? null : Git != CurrentGit;
}
