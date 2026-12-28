namespace StudioX.Application;

using StudioX.Engine;

public sealed record BuildHistorySnapshot(string Id, DateTimeOffset RecordedAtUtc, BuildDetails Details,
    BuildMemoryReport Memory, double? BuildSeconds)
{
    public string DisplayName => BuildHistorySummary.From(this).DisplayName;
}
