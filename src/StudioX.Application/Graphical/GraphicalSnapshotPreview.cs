namespace StudioX.Application;

/// <summary>只允许应用服务按原预览提交，不能由调用方自行构造路径或改写拟恢复内容。</summary>
public sealed class GraphicalSnapshotPreview
{
    public string Path
    {
        get;
    }
    public string? Region
    {
        get;
    }
    public string Baseline
    {
        get;
    }
    public string Current
    {
        get;
    }
    public string Proposed
    {
        get;
    }
    public string Diff
    {
        get;
    }
    public bool Conflict
    {
        get;
    }
    public bool CanRestore => !Conflict && Bytes is not null;

    internal string SnapshotId
    {
        get;
    }
    internal GraphicalSnapshotGit? GitAtPreview
    {
        get; init;
    }
    internal byte[]? Expected
    {
        get;
    }
    internal byte[]? Bytes
    {
        get;
    }

    internal GraphicalSnapshotPreview(string id, string path, string? region, string baseline, string current, string proposed,
        string diff, bool conflict, byte[]? expected, byte[]? bytes)
    {
        SnapshotId = id;
        Path = path;
        Region = region;
        Baseline = baseline;
        Current = current;
        Proposed = proposed;
        Diff = diff;
        Conflict = conflict;
        Expected = expected;
        Bytes = bytes;
    }
}
