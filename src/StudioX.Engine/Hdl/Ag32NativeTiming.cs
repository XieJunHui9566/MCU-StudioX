namespace StudioX.Engine.Hdl;

using System.Globalization;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>自定义逻辑的 Supra 简报与基础映射的压缩报告格式不同。未约束的路径须单独说明。</summary>
internal sealed record Ag32NativeTiming(decimal? Setup, decimal? Hold, int Covered, int Total, string Critical, string[] Uncovered)
{
    internal static readonly string[] ReportFiles = ["setup.rpt", "hold.rpt", "coverage.rpt", "supra.log"];
    private string FrequencyNote { get; init; } = "";
    private string? FinalClocks
    {
        get; init;
    }
    private HashSet<string> ClockPaths { get; init; } = new(StringComparer.Ordinal);
    internal decimal? Margin => Setup is decimal setup && Hold is decimal hold ? Math.Min(setup, hold) : null;

    private static string Format(decimal? value) => value?.ToString("0.###", CultureInfo.InvariantCulture) is { } s ? s + " ns" : "无可分析路径";
    internal string Summary => $"片内逻辑时序 · 建立 {Format(Setup)} · 保持 {Format(Hold)} · 约束覆盖 {Covered}/{Total}" + FrequencyNote +
        (Covered == Total ? "" : $"（另有 {Total - Covered} 条连接未覆盖）\n" +
            string.Join("\n", Uncovered.Take(8).Select(s => "未覆盖 · " + s)) +
            "\n请核对外部接口及自定义 SDC，完整清单见 coverage.rpt。");

    // 打包后的切片占用与逻辑原语数量不同。沿用当前器件日志的分母，不推算 RAM 容量。
    internal static string? ResourceSummary(string diagnostic) => Resources(diagnostic)?.ToString();

    internal static Ag32RouteResources? Resources(string diagnostic)
    {
        var primitives = Regex.Match(diagnostic,
            @"(?m)^Build Primitives - LUT#\s*:\s*(\d+)\s+FF#\s*:\s*(\d+)\s+SRAM#\s*:\s*(\d+)\s+BRAM#\s*:\s*(\d+)");
        var slices = Regex.Match(diagnostic, @"(?m)^[ \t]*Logic\s+Slices\s*:\s*(\d+/\d+)", RegexOptions.RightToLeft);
        if (!primitives.Success || !slices.Success)
        {
            return null;
        }
        // 部分 Supra 版本把 alta_bram9k 计入 OTHER，实际块数以打包后的占用表为准。
        var blocks = Regex.Match(diagnostic, @"(?m)^[ \t]*Total\s+Block Rams\s*:\s*(\d+)\s*/\s*\d+", RegexOptions.RightToLeft);
        var p = primitives.Groups;
        static int Number(Group g) => int.Parse(g.Value, CultureInfo.InvariantCulture);
        return new(slices.Groups[1].Value, Number(p[1]), Number(p[2]), Number(p[3]),
            Number(blocks.Success ? blocks.Groups[1] : p[4]));
    }

    internal void RequirePassing(string run, bool requireCoverage = false)
    {
        if (Setup < 0 || Hold < 0)

        {
            throw Error($"{Summary}\n时序余量为负，已阻止下载。请检查关键路径、时钟和约束。" +
                            (Critical.Contains("rv32 to rv32", StringComparison.Ordinal)
                                ? "\n若为片内 GPIO 组合回环，可在“片内互联”中将 MCU 写入端改为寄存 1 拍。" : "") +
                            $"\n{Critical}\n原始报告位于 {run}");
        }
        if (Uncovered.Length != Total - Covered)

        {
            throw Error($"时序覆盖报告缺少完整端点清单，请重新编译。原始报告位于 {run}");
        }
        if (requireCoverage && (Covered != Total || Margin == null))

        {
            throw Error($"轻量 IP 时序覆盖不完整，已阻止下载。\n{Summary}\n原始报告位于 {run}");
        }
        if (Uncovered.Any(u => u is "gclksw_inst|clkout => gclksw_gen|clkin" or
            "pll_inst|clkfbout => pll_inst|clkfb" or "pll_inst|clkout3 => PLL_CLKOUT[3]_gclkgen|clkin"))

        {
            throw Error($"{Summary}\n固定时钟布线约束不完整，已阻止下载。原始报告位于 {run}");
        }
    }

    private static StudioXException Error(string message) => new("AG32_LOGIC_TIMING", message);

    // 约束文件相同仍可能因网表变化丢失时钟域。逐一比较目标频率和传输方向，不能让低频域替代高速域。
    internal void RequireSameClockPaths(Ag32NativeTiming original)
    {
        if (FinalClocks is null && original.FinalClocks is null)
        {
            return;
        }
        static HashSet<(string Name, decimal Mhz)> Targets(string? clocks)
        {
            HashSet<(string, decimal)> result = [];
            foreach (var line in (clocks ?? "").Split('\n'))
            {
                if (!line.Contains("User constraint:", StringComparison.Ordinal))
                {
                    continue;
                }
                var match = Regex.Match(line, @"User constraint:\s*([\d.]+)MHz,.*Clock:\s*([^,\r\n]+)");
                if (!match.Success || !decimal.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var mhz) || mhz <= 0)

                {
                    throw Error($"无法核对布线后的目标时钟。\n{line}");
                }
                result.Add((match.Groups[2].Value.Trim(), mhz));
            }
            if (result.Count == 0)
            {
                throw Error("布线报告缺少目标时钟，无法核对综合优化结果。");
            }
            return result;
        }

        var expected = Targets(original.FinalClocks);
        var actual = Targets(FinalClocks);
        if (!expected.SetEquals(actual))

        {
            throw Error("综合优化前后的目标时钟或约束频率不一致。\n" +
                            string.Join("\n", expected.Except(actual).Concat(actual.Except(expected)).Select(t => $"{t.Name} · {t.Mhz} MHz")));
        }
        foreach (var path in original.ClockPaths)

        {
            if (!ClockPaths.Contains(path))
            {
                throw Error($"综合优化后缺少原有时钟路径。\n{path}");
            }
        }
    }

    // 硬宏有独立的频率上限。即使所有寄存器路径余量都为正，也要逐个核对时钟。
    private static string FrequencyLimits(string clocks)
    {
        var note = "";
        decimal? nearest = null;
        foreach (var line in clocks.Split('\n'))
        {
            if (!line.Contains("Restricted Fmax:", StringComparison.Ordinal))
            {
                continue;
            }
            var match = Regex.Match(line, @"User constraint:\s*([\d.]+)MHz,.*Clock:\s*([^,]+),\s*Restricted Fmax:\s*([\d.]+)MHz");
            if (!match.Success || !decimal.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var target) ||
                !decimal.TryParse(match.Groups[3].Value, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var limit) || limit <= 0)

            {
                throw Error($"无法解析最终时钟频率限制。\n{line}");
            }
            if (target > limit)

            {
                throw Error($"时钟 {match.Groups[2].Value} 的 {target} MHz 约束超过器件限制 {limit} MHz，已阻止下载。\n{line}");
            }
            if (nearest == null || limit - target < nearest)
            {
                nearest = limit - target;
                note = $" · {match.Groups[2].Value} 目标 {target} MHz，器件限频 {limit} MHz";
            }
        }
        return note;
    }

    // 独立 BUSCLK 由转换器固定接到 PLL 输出 3。不能只检查两个域各自的余量，
    // 用户 SDC 若把它们声明为异步，握手与数据路径会从最终时钟表中消失。
    private static void RequireStorePaths(string clocks, string transfers, decimal mhz)
    {
        var bus = Regex.Match(clocks, @"User constraint:\s*([\d.]+)MHz,[^\n]*Clock:\s*pll_inst\|clkout3\b");
        if (!bus.Success || !decimal.TryParse(bus.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var target) || Math.Abs(target - mhz) > 0.0005m)

        {
            throw Error($"M9K 的 BUSCLK 目标 {mhz} MHz 与最终 PLL 时钟报告不符，请检查 pins.ve 和时序约束。");
        }

        foreach (var path in new[] { "with clock pll_inst|clkout3", "from clock pll_inst|clkout0 to pll_inst|clkout3",
                     "from clock pll_inst|clkout3 to pll_inst|clkout0" })

        {
            foreach (var kind in new[] { "setup", "hold" })

            {
                if (!Regex.IsMatch(transfers, $@"(?m)^\s*Worst\s+{kind}:\s+-?[\d.]+, {Regex.Escape(path)}\s*$"))

                {
                    throw Error($"M9K 缺少 {kind} 时序路径，已阻止下载。请核对 SYSCLK、BUSCLK 和 SDC。\n{path}");
                }
            }
        }
    }

    internal static async Task<Ag32NativeTiming> ReadAsync(string run, string routeLog, bool requireClockPaths,
        CancellationToken token, decimal? storeMhz = null)
    {
        async Task<string> Report(string name)
        {
            var path = PathBoundary.Resolve(run, name);
            if (!File.Exists(path) || new FileInfo(path).Length is <= 0 or > 8 * 1024 * 1024)

            {
                throw Error("缺少有效的逻辑时序报告 " + path);
            }
            return await File.ReadAllTextAsync(path, token);
        }

        var report = await Report("coverage.rpt");
        var coverage = Regex.Match(report,
            @"(?m)^[ \t]*User constraints covered (\d+) connections out of (\d+) total,");
        if (!coverage.Success || !int.TryParse(coverage.Groups[1].Value, out var covered) ||
            !int.TryParse(coverage.Groups[2].Value, out var total) || covered > total || total == 0)

        {
            throw Error("无法读取逻辑时序覆盖率，请检查 " + Path.Combine(run, "coverage.rpt"));
        }
        var uncovered = Regex.Matches(report, @"(?m)^[ \t]*Uncovered connection:[ \t]+([^\r\n]+)")
            .Select(m => m.Groups[1].Value.Trim()).ToArray();

        async Task<(decimal? Value, string Path)> ReadSlack(string file, string kind)
        {
            var text = await Report(file);
            decimal? min = null;
            var path = "";
            var empty = false;
            foreach (var line in text.Split('\n').Select(s => s.Trim()))
            {
                // Supra 对仅有最大延时预算的电路会输出这对哨兵。不得当作巨大正余量。
                if (line == "Worst +1.0e+30, Best -1.0e+30")
                {
                    empty = true;
                    continue;
                }
                if (!line.StartsWith("Worst ", StringComparison.Ordinal) && !line.StartsWith(kind + " ", StringComparison.Ordinal))
                {
                    continue;
                }
                var m = Regex.Match(line, @"^\w+\s+(-?\d+(?:\.\d+)?),");
                if (!m.Success || !decimal.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var value))

                {
                    throw Error($"无法解析 {file} 的时序余量。\n{line}");
                }
                if (min is null || value <= min)
                {
                    (min, path) = (value, line);
                }
            }
            if (!text.Contains("Coverage report", StringComparison.Ordinal) ||
                min is null && !empty && !text.Contains("No paths", StringComparison.OrdinalIgnoreCase) &&
                !text.TrimStart().StartsWith("Coverage report", StringComparison.Ordinal))

            {
                throw Error($"逻辑时序报告不完整，请检查 {Path.Combine(run, file)}");
            }
            return (min, path);
        }
        var setup = await ReadSlack("setup.rpt", "Setup");
        var hold = await ReadSlack("hold.rpt", "Hold");
        // 简报可能只给出到端口的路径，即使同一份布局中 PLL 域寄存器间的余量更小。
        // 只读取最终布线后的时钟表，不能混入布线优化中间轮次的估算值。
        var final = routeLog.LastIndexOf("*** Post Routing Timing Report ***", StringComparison.Ordinal);
        var start = final < 0 ? -1 : routeLog.IndexOf("Clock transfer report:", final, StringComparison.Ordinal);
        var end = start < 0 ? -1 : routeLog.IndexOf("Coverage report", start, StringComparison.Ordinal);
        var clockSetup = false;
        var clockHold = false;
        HashSet<string> paths = new(StringComparer.Ordinal);
        if (end > start)
        {
            foreach (var line in routeLog[start..end].Split('\n').Select(s => s.Trim()))
            {
                if (!line.StartsWith("Worst ", StringComparison.Ordinal))
                {
                    continue;
                }
                var m = Regex.Match(line, @"^Worst\s+(setup|hold):\s+(-?\d+(?:\.\d+)?),");
                if (!m.Success || !decimal.TryParse(m.Groups[2].Value, CultureInfo.InvariantCulture, out var value))

                {
                    throw Error($"无法解析 supra.log 中的最终时钟余量。\n{line}");
                }
                paths.Add(m.Groups[1].Value + " " + line[m.Length..].Trim());
                if (m.Groups[1].Value == "setup")
                {
                    clockSetup = true;
                    if (setup.Value is null || value < setup.Value)
                    {
                        setup = (value, line);
                    }
                }
                else
                {
                    clockHold = true;
                    if (hold.Value is null || value < hold.Value)
                    {
                        hold = (value, line);
                    }
                }
            }
        }
        if ((requireClockPaths || storeMhz is > 0) && (!clockSetup || !clockHold))

        {
            throw Error($"缺少布线后的时钟建立或保持报告，请核对 {Path.Combine(run, "supra.log")}。");
        }
        var clocks = start > final && final >= 0 ? routeLog[final..start] : "";
        if (storeMhz is > 0)

        {
            RequireStorePaths(clocks, routeLog[start..end], storeMhz.Value);
        }
        return new(setup.Value, hold.Value, covered, total,
            setup.Value is not null && (hold.Value is null || setup.Value <= hold.Value) ? setup.Path : hold.Path, uncovered)
        {
            FrequencyNote = FrequencyLimits(clocks),
            FinalClocks = clocks,
            ClockPaths = paths
        };
    }
}
