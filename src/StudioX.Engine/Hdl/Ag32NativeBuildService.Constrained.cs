namespace StudioX.Engine.Hdl;

public sealed partial class Ag32NativeBuildService
{
    // 先保留常规构建选出的完整布局。附加约束只能由原构建路径加载，候选不能另写预算。
    private static async Task<Ag32NativeTiming> ImproveConstrainedAsync(string run, Ag32NativeTiming original,
        Ag32TimingOptimization mode, bool managed, bool portOnly, bool requireCoverage, Func<Task> map, Func<int?, Task<Ag32NativeTiming>> route,
        Func<Task> verifyPins, Action<string> report, CancellationToken token)
    {
        var prior = Path.Combine(run, "original-route");
        report($"常规布局建立 {original.Setup} ns，保持 {original.Hold} ns，核对约束后比较布局。\n{original.Critical}");
        if (!portOnly)
        {
            report("无法将全部附加 SDC 确认为简单端口延时，固定原网表和时钟分配，仅优化布局布线。");
        }

        async Task<Ag32NativeTiming> TryAsync(bool remap, Ag32NativeTiming incumbent)
        {
            return await Ag32RouteSelection.TryImproveAsync(run, incumbent, async () =>
            {
                if (remap)
                {
                    report("保留寄存器边界，尝试组合逻辑映射。");
                    await map();
                }
                else
                {
                    report("复用原网表和完整 SDC，比较额外的布局。");
                    foreach (var name in Ag32RouteSelection.MapFiles)

                    {
                        File.Copy(Path.Combine(prior, name), Path.Combine(run, name));
                    }
                }
                await Ag32ConstraintGuard.CheckMapAsync(run, remap, managed, token);
                var candidate = await Ag32RouteSelection.RunAsync(run, false, true, route, report, token,
                    baseline: incumbent, reuseMapping: !remap, mode: mode);
                candidate.RequirePassing(run, requireCoverage);
                Ag32ConstraintGuard.CheckRoute(run, portOnly, await File.ReadAllTextAsync(Path.Combine(run, "supra.log"), token));
                await verifyPins();
                return candidate;
            }, report, token, remap ? "rejected-logic" : "rejected-layout");
        }

        // IP 的瓶颈常在固定 AHB 或 IO 路径，优先保留网表。纯逻辑上的端口约束可先尝试组合映射。
        var remapFirst = portOnly && !managed;
        var timing = await TryAsync(remapFirst, original);
        if (portOnly && (mode == Ag32TimingOptimization.HighPerformance || ReferenceEquals(timing, original)))

        {
            timing = await TryAsync(!remapFirst, timing);
        }
        if (!ReferenceEquals(timing, original))

        {
            report($"已核对端口和时序路径，采用优化布局，建立余量 {original.Setup} → {timing.Setup} ns。");
        }
        else if (Ag32NativeTiming.ResourceSummary(await File.ReadAllTextAsync(Path.Combine(run, "supra.log"), token)) is { } summary)

        {
            report(summary);
        }
        return timing;
    }
}
