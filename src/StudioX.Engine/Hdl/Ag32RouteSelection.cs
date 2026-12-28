namespace StudioX.Engine.Hdl;

using StudioX.Foundation;

/// <summary>在同一网表和约束上择优。位流、时序报告和布线后网表必须来自同一次布局。</summary>
internal static class Ag32RouteSelection
{
    // 只给保护寄存器的高强度布局追加预算。超过目标就停止，不用平均值抵消失败路径。
    private static readonly (int Seed, string Folder)[] Attempts =
        [(666, "first-route"), (888, "second-route"), (321, "third-route")];

    internal static async Task<Ag32NativeTiming> RunAsync(string run, bool preserve, bool compareMargin,
        Func<int?, Task<Ag32NativeTiming>> route, Action<string> report, CancellationToken token,
        bool compareAll = false)
    {
        if (!preserve)
        {
            return await route(null);
        }
        var image = Path.Combine(run, "pins.bin");
        (int Index, Ag32NativeTiming Timing, byte[] Image)? best = null;

        for (int i = 0; ; i++)
        {
            token.ThrowIfCancellationRequested();
            var current = await route(Attempts[i].Seed);
            var margin = current.Covered == current.Total ? current.Margin : null;
            bool improves = margin >= 0 && (best == null || margin > best.Value.Timing.Margin);
            var goal = !compareMargin ? 0m : i == 0 ? 0.35m : 0.25m;
            // 稳定性回归保留每个种子的报告，普通工程继续按余量提前结束。
            bool stop = compareAll ? i == Attempts.Length - 1 :
                margin == null || margin >= goal || best?.Timing.Margin >= goal ||
                i == (compareMargin ? Attempts.Length - 1 : 1);
            if (stop && (improves || best == null))
            {
                if (i > 0 && improves)
                {
                    report($"采用种子 {Attempts[i].Seed} 的布局。");
                }
                return current;
            }

            report($"布局种子 {Attempts[i].Seed} · {current.Summary}\n{current.Critical}");
            if (improves)
            {
                // 只有当前最优且完整覆盖的位流驻留在内存，其他布局目录只留诊断材料。
                if (!File.Exists(image) || new FileInfo(image).Length is <= 0 or > 102400)

                {
                    throw new StudioXException("AG32_LOGIC_IMAGE", "布局位流缺失或大小无效。");
                }
                best = (i, current, await File.ReadAllBytesAsync(image, token));
            }
            MoveReports(run, Path.Combine(run, Attempts[i].Folder));
            File.Delete(image);
            if (stop)
            {
                break;
            }
            report((compareAll ? "" : $"最小余量不足 {goal} ns，") + $"复用网表和约束，比较种子 {Attempts[i + 1].Seed} 的布局。");
        }

        var winner = best!.Value;
        var prior = Path.Combine(run, Attempts[winner.Index].Folder);
        MoveReports(prior, run);
        Directory.Delete(prior);
        await File.WriteAllBytesAsync(image, winner.Image, token);
        report($"保留种子 {Attempts[winner.Index].Seed} 的布局，后续布局未改善完整覆盖下的最小余量。");
        if (Ag32NativeTiming.ResourceSummary(await File.ReadAllTextAsync(Path.Combine(run, "supra.log"), token)) is { } resources)

        {
            report(resources);
        }
        return winner.Timing;
    }

    private static void MoveReports(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Ag32NativeTiming.ReportFiles.Concat(["route.tcl", "fmax.rpt", "pins_routed.v"]))

        {
            File.Move(Path.Combine(source, file), Path.Combine(destination, file));
        }
        Directory.Move(Path.Combine(source, "alta_db"), Path.Combine(destination, "alta_db"));
    }
}
