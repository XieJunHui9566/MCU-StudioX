namespace StudioX.Application;

/// <summary>历史下拉框只保留定位和显示字段，不引用 MAP 符号列表。</summary>
public sealed record BuildHistorySummary(string Id, DateTimeOffset RecordedAtUtc, string ProjectName, string SourceStamp)
{
    public string DisplayName => $"{RecordedAtUtc.ToLocalTime():MM-dd HH:mm:ss} · {ProjectName} · {SourceStamp[..Math.Min(8, SourceStamp.Length)]}";

    public static BuildHistorySummary From(BuildHistorySnapshot snapshot) =>
        new(snapshot.Id, snapshot.RecordedAtUtc, snapshot.Details.Project.Name, snapshot.Details.SourceStamp);
}
