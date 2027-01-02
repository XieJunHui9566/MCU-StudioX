namespace StudioX.Engine.Hdl;

using StudioX.Foundation;

/// <summary>在同一网表和约束上择优。位流、时序报告和布线后网表必须来自同一次布局。</summary>
internal static class Ag32RouteSelection
{
    private static readonly string[] RouteFolders = ["first-route", "second-route", "third-route", "fourth-route", "fifth-route"];
    private static readonly int[] InitialSeeds = [666, 888, 321];
    private static readonly int[] MappedSeeds = [321, 888, 3, 42, 137];
    // 原网表可能已用过 666、888、321，避免重放相同布局。
    private static readonly int[] AdditionalSeeds = [3, 42, 137, 17, 97];

    internal static bool ShouldOptimize(Ag32NativeTiming timing, bool constrained, Ag32TimingOptimization mode)
    {
        if (timing.Margin is null || timing.Total - timing.Covered != timing.Uncovered.Length)
        {
            return false;
        }
        return mode switch
        {
            Ag32TimingOptimization.Fast => timing.Margin < 0,
            Ag32TimingOptimization.Balanced => constrained
                ? timing.Setup < 0.85m || timing.Hold < 0.6m
                : timing.Setup < 0.85m && timing.Hold >= 0,
            Ag32TimingOptimization.HighPerformance => true,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
    }

    internal static async Task<Ag32NativeTiming> RunAsync(string run, bool preserve, bool compareMargin,
        Func<int?, Task<Ag32NativeTiming>> route, Action<string> report, CancellationToken token,
        bool compareAll = false, Ag32NativeTiming? baseline = null, bool reuseMapping = false,
        Ag32TimingOptimization mode = Ag32TimingOptimization.Balanced)
    {
        if (!preserve && baseline is null)
        {
            return await route(null);
        }
        var seeds = baseline is null ? InitialSeeds : reuseMapping ? AdditionalSeeds : MappedSeeds;
        // 常规布局及专项验收保留原来的种子。高性能在额外方案上扩大搜索，快速遇到通过的布局就停止。
        var exhaustive = baseline is not null && mode == Ag32TimingOptimization.HighPerformance;
        var limit = exhaustive ? seeds.Length : compareMargin || compareAll ? 3 : 2;
        var image = Path.Combine(run, "pins.bin");
        (int Index, Ag32NativeTiming Timing, byte[] Image)? best = null;

        for (int i = 0; ; i++)
        {
            token.ThrowIfCancellationRequested();
            var current = await route(seeds[i]);
            if (baseline is not null)
            {
                RequireComparable(current, baseline);
            }
            var margin = current.Covered == current.Total || baseline is not null ? current.Margin : null;
            bool eligible = baseline is null || margin >= baseline.Margin && current.Setup >= baseline.Setup;
            bool improves = eligible && margin >= 0 && (best == null || margin > best.Value.Timing.Margin ||
                baseline is not null && margin == best.Value.Timing.Margin && current.Setup > best.Value.Timing.Setup);
            // 保持余量常由固定 IO 或复位路径限制。最小余量相同时，优先扩大建立余量。
            // 目标只用于提前结束搜索，最终能否通过始终由实际建立、保持及覆盖报告决定。
            var goal = baseline is not null ? 0.6m : !compareMargin ? 0m : i == 0 ? 0.35m : 0.25m;
            var met = baseline is not null
                ? eligible && margin >= goal && current.Setup >= 0.85m
                : margin >= goal || best?.Timing.Margin >= goal;
            // 稳定性回归保留每个种子的报告，普通工程继续按余量提前结束。
            bool stop = i == limit - 1 || !compareAll && !exhaustive &&
                (margin == null || (mode == Ag32TimingOptimization.Fast ? margin >= 0 && eligible : met));
            if (stop && (improves || best == null))
            {
                if (i > 0 && improves)
                {
                    report($"采用种子 {seeds[i]} 的布局。");
                }
                return current;
            }

            report($"布局种子 {seeds[i]} · {current.Summary}\n{current.Critical}");
            if (improves)
            {
                // 只有当前最优且符合覆盖要求的位流驻留在内存，其他布局目录只留诊断材料。
                if (!File.Exists(image) || new FileInfo(image).Length is <= 0 or > 102400)

                {
                    throw new StudioXException("AG32_LOGIC_IMAGE", "布局位流缺失或大小无效。");
                }
                best = (i, current, await File.ReadAllBytesAsync(image, token));
            }
            MoveReports(run, Path.Combine(run, RouteFolders[i]));
            File.Delete(image);
            if (stop)
            {
                break;
            }
            var reason = baseline is not null ? "继续改善建立和保持余量，" :
                mode == Ag32TimingOptimization.Fast ? "当前时序未通过，" : $"最小余量不足 {goal} ns，";
            report((compareAll ? "" : reason) + $"复用网表和约束，比较种子 {seeds[i + 1]} 的布局。");
        }

        var winner = best!.Value;
        var prior = Path.Combine(run, RouteFolders[winner.Index]);
        MoveReports(prior, run);
        Directory.Delete(prior);
        await File.WriteAllBytesAsync(image, winner.Image, token);
        report($"保留种子 {seeds[winner.Index]} 的布局，后续布局未改善符合覆盖要求的最小余量。");
        if (Ag32NativeTiming.ResourceSummary(await File.ReadAllTextAsync(Path.Combine(run, "supra.log"), token)) is { } resources)

        {
            report(resources);
        }
        return winner.Timing;
    }

    private static void RequireComparable(Ag32NativeTiming current, Ag32NativeTiming original)
    {
        current.RequireSameClockPaths(original);
        // 自定义设计可能已有未声明外部时序的端点。优化不得丢失原先已覆盖的路径。
        if (current.Margin is null || current.Total - current.Covered != current.Uncovered.Length ||
            current.Uncovered.Except(original.Uncovered, StringComparer.Ordinal).Any())

        {
            throw new StudioXException("AG32_LOGIC_TIMING", "优化布局缺少建立或保持报告，或出现新的未覆盖连接。\n" + current.Summary);
        }
    }

    private static readonly string[] RouteFiles = [.. Ag32NativeTiming.ReportFiles, "route.tcl", "fmax.rpt", "pins_routed.v"];
    internal static readonly string[] MapFiles = ["pins.vqm", "map.tcl", "mapper.log", "studiox-clocks.sdc"];

    // 只移动工具输出，工程输入快照和完整构建日志始终留在原目录。失败的中间结果可能不完整。
    internal static void MoveMapping(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in RouteFiles.Concat(MapFiles).Concat(YosysRunner.LogicResources)
            .Concat(YosysRunner.CounterResources).Append("increment.v"))

        {
            if (File.Exists(Path.Combine(source, file)))

            {
                File.Move(Path.Combine(source, file), Path.Combine(destination, file));
            }
        }
        foreach (var name in RouteFolders.Append("alta_db"))

        {
            if (Directory.Exists(Path.Combine(source, name)))

            {
                Directory.Move(Path.Combine(source, name), Path.Combine(destination, name));
            }
        }
    }

    // 跨网表择优。原位流只留在内存中，拒绝候选、工具失败或取消时恢复与原报告配套的产物。
    internal static async Task<Ag32NativeTiming> TryImproveAsync(string run, Ag32NativeTiming original,
        Func<Task<Ag32NativeTiming>> attempt, Action<string> report, CancellationToken token,
        string rejected = "rejected-route")
    {
        // 高性能可依次比较分段、组合映射和原网表布局。每次只暂存当前胜者，常规布局留作约束核对。
        var prior = new[] { "original-route", "first-improvement", "second-improvement" }
            .Select(name => Path.Combine(run, name)).First(folder => !Directory.Exists(folder));
        var image = Path.Combine(run, "pins.bin");
        if (!File.Exists(image) || new FileInfo(image).Length is <= 0 or > 102400)

        {
            throw new StudioXException("AG32_LOGIC_IMAGE", "原始位流缺失或大小无效。");
        }
        var bytes = await File.ReadAllBytesAsync(image, token);
        MoveMapping(run, prior);
        File.Delete(image);
        var accepted = false;
        try
        {
            var candidate = await attempt();
            token.ThrowIfCancellationRequested();
            RequireComparable(candidate, original);
            candidate.RequirePassing(run);
            if (RouteFiles.Concat(MapFiles).Append("pins.bin").Any(f => !File.Exists(Path.Combine(run, f)) ||
                new FileInfo(Path.Combine(run, f)).Length == 0) || new FileInfo(image).Length > 102400)

            {
                throw new StudioXException("AG32_LOGIC_IMAGE", "优化布局的报告、网表或位流无效。");
            }
            var before = await File.ReadAllBytesAsync(Path.Combine(prior, "studiox-clocks.sdc"), token);
            var after = await File.ReadAllBytesAsync(Path.Combine(run, "studiox-clocks.sdc"), token);
            if (!before.AsSpan().SequenceEqual(after))

            {
                throw new StudioXException("AG32_LOGIC_TIMING", "优化综合后时序约束发生变化。");
            }
            if (candidate.Setup >= original.Setup && candidate.Margin >= original.Margin &&
                (candidate.Setup > original.Setup || candidate.Margin > original.Margin))
            {
                accepted = true;
                return candidate;
            }
            report($"优化布局未改善原有时序，保留原布局。\n{candidate.Summary}");
        }
        catch (StudioXException ex) when (ex.Code is "AG32_LOGIC_TIMING" or "AG32_LOGIC_TOOL" or
            "AG32_LOGIC_ROUTE" or "AG32_LOGIC_IMAGE" or "AG32_LOGIC_MAP" or "HDL_SYNTHESIS" or
            "AG32_GPIO_OPTIONS" or "AG32_LOGIC_OUTPUT")
        {
            report($"拒绝候选，保留原布局。{ex.Code} · {ex.Message}");
        }
        finally
        {
            if (!accepted)
            {
                File.Delete(image);
                MoveMapping(run, Path.Combine(run, rejected));
                MoveMapping(prior, run);
                Directory.Delete(prior);
                await File.WriteAllBytesAsync(image, bytes, CancellationToken.None);
            }
        }
        return original;
    }

    private static void MoveReports(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in RouteFiles)

        {
            File.Move(Path.Combine(source, file), Path.Combine(destination, file));
        }
        Directory.Move(Path.Combine(source, "alta_db"), Path.Combine(destination, "alta_db"));
    }
}
