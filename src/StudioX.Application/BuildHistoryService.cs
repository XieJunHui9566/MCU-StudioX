namespace StudioX.Application;

using StudioX.Engine;
using StudioX.Foundation;

public sealed class BuildHistoryService(string dataDirectory, BuildMemoryService memory)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly BuildHistoryStore store = new(dataDirectory);
    public Task<IReadOnlyList<BuildHistorySnapshot>> ListAsync(string project, CancellationToken token = default) =>
        Task.Run(() => store.LoadAsync(project, null, null, token), token);

    public Task<IReadOnlyList<BuildHistorySummary>> SummariesAsync(string project, CancellationToken token = default) =>
        Task.Run(() => store.SummariesAsync(project, token), token);

    public Task<(BuildHistorySnapshot Before, BuildHistorySnapshot After)> SelectAsync(string project,
        BuildHistorySummary before, BuildHistorySummary after, CancellationToken token = default) => Task.Run(async () =>
    {
        var items = await store.LoadAsync(project, before.Id, after.Id, token);
        BuildHistorySnapshot Locate(BuildHistorySummary expected) =>
            items.SingleOrDefault(item => BuildHistorySummary.From(item) == expected) ??
                throw new StudioXException("BUILD_HISTORY_CHANGED", "选中的构建快照已变化，请刷新历史后重新选择。");
        return (Locate(before), Locate(after));
    }, token);

    public async Task<BuildHistorySnapshot> CaptureAsync(string project, double? seconds = null, CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var details = await BuildDetailsService.ReadAsync(project, token).ConfigureAwait(false);
            var report = await memory.ReadAsync(project, token).ConfigureAwait(false);
            if (report.Targets.Count == 0 || report.Targets.Any(t => t.Diagnostic is not null))
            {
                throw new StudioXException("BUILD_HISTORY_MEMORY", "本次构建没有完整静态内存统计，未保存比较快照。");
            }
            var snapshot = new BuildHistorySnapshot(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, details, report, seconds);
            await store.AppendAsync(project, snapshot, token).ConfigureAwait(false);
            return snapshot;
        }
        finally
        {
            gate.Release();
        }
    }
    public static IReadOnlyList<BuildComparisonRow> Compare(BuildHistorySnapshot before, BuildHistorySnapshot after)
        => Compare(before, after, default);

    public static IReadOnlyList<BuildComparisonRow> Compare(BuildHistorySnapshot before, BuildHistorySnapshot after,
        CancellationToken token)
    {
        if (before.Details.Project.DeviceId != after.Details.Project.DeviceId || before.Details.Project.ToolsetId != after.Details.Project.ToolsetId)
        {
            throw new StudioXException("BUILD_COMPARE_TARGET", "器件或工具系列不同，不能直接比较。");
        }
        var rows = new List<BuildComparisonRow>();
        void Add(string category, IEnumerable<(string Name, long Value)> left, IEnumerable<(string Name, long Value)> right)
        {
            var values = new Dictionary<string, (long Left, long Right)>(StringComparer.Ordinal);
            foreach (var (name, bytes) in left)
            {
                token.ThrowIfCancellationRequested();
                values[name] = (checked(values.GetValueOrDefault(name).Left + bytes), 0);
            }
            foreach (var (name, bytes) in right)
            {
                token.ThrowIfCancellationRequested();
                var pair = values.GetValueOrDefault(name);
                values[name] = (pair.Left, checked(pair.Right + bytes));
            }
            foreach (var (name, pair) in values)

            {
                rows.Add(new(category, name, pair.Left, pair.Right));
            }
        }
        Add("存储区/字节", before.Memory.Targets.SelectMany(t => t.Regions.Select(r => (t.Name + "/" + r.Name, checked((long)r.Used)))), after.Memory.Targets.SelectMany(t => t.Regions.Select(r => (t.Name + "/" + r.Name, checked((long)r.Used)))));
        Add("符号/字节", before.Details.Contributions.Select(c => (c.Category + "/" + c.Name + " · " + c.File, c.Bytes)), after.Details.Contributions.Select(c => (c.Category + "/" + c.Name + " · " + c.File, c.Bytes)));
        Add("文件/字节", before.Details.Contributions.Select(c => (c.File, c.Bytes)), after.Details.Contributions.Select(c => (c.File, c.Bytes)));
        Add("编译步骤/毫秒", before.Details.Timings.Select(c => (c.File, c.Milliseconds)), after.Details.Timings.Select(c => (c.File, c.Milliseconds)));
        token.ThrowIfCancellationRequested();
        return rows.OrderBy(r => r.Category switch { "存储区/字节" => 0, "文件/字节" => 1, "符号/字节" => 2, _ => 3 })
            .ThenByDescending(r => Math.Abs(r.Difference)).ToArray();
    }
    public Task ExportAsync(BuildHistorySnapshot before, BuildHistorySnapshot after, string file, CancellationToken token = default)
        => Task.Run(() => JsonStore.WriteAsync(file, new
        {
            before,
            after,
            comparison = Compare(before, after, token)
        }, token), token);
}
