namespace StudioX.Engine.Hdl;

using System.Globalization;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>受管 IP 与附加 SDC 的额外优化条件。只检查工具快照，不修改或解释执行用户约束。</summary>
internal static class Ag32ConstraintGuard
{
    internal const int PathLimit = 65536;
    internal static readonly string[] Reports = ["alta_db/studiox-setup.rpt", "alta_db/studiox-hold.rpt"];

    // 只有明确命中封装脚的简单延时可跨网表复用。内部对象、时钟例外、通配、Tcl 等只允许原网表布局。
    internal static bool PortDelaysOnly(string sdc, string vex)
    {
        var pads = Regex.Matches(vex, @"(?m)^[ \t]*([A-Za-z_][A-Za-z_0-9]*)[ \t]+PIN_\d+[ \t]*\r?$")
            .Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        foreach (var raw in sdc.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim(' ', '\t');
            if (line.EndsWith('\\'))
            {
                return false;
            }
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            // 简单标识符可以省略成对花括号。仍不接受变量替换、反斜杠、通配和多端口列表。
            const string port = @"(?<pin>[A-Za-z_][A-Za-z_0-9]*)";
            var match = Regex.Match(line,
                @"\Aset_(?:min|max)_delay[ \t]+-(?:from|to)[ \t]+\[get_ports[ \t]+(?:\{" + port + @"\}|" + port +
                @")\][ \t]+(?<ns>[0-9]+(?:\.[0-9]+)?)\z");
            if (!match.Success || !pads.Contains(match.Groups["pin"].Value) ||
                !decimal.TryParse(match.Groups["ns"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var ns) ||
                ns <= 0)
            {
                return false;
            }
        }
        return true;
    }

    // 寄存器的组合数据输入可以改变。逐个核对顶层端口、寄存器身份、时钟、复位和输出。
    internal static bool SameBoundaries(string originalVqm, string candidateVqm)
    {
        static string[]? Read(string vqm)
        {
            var boundary = Regex.Matches(vqm, @"(?m)^[ \t]*(?:input|output|inout)[ \t]+[^;\r\n]+;")
                .Select(m => m.Value.Trim()).ToList();
            if (boundary.Count == 0)
            {
                return null;
            }
            var registers = Regex.Matches(vqm, @"(?m)^[ \t]*dffeas\s+(\S+)\s+\(([^;]*)\);");
            if (registers.Count == 0 || registers.Count != Regex.Count(vqm, @"(?m)^[ \t]*dffeas\b"))
            {
                return null;
            }
            foreach (Match reg in registers)
            {
                var ports = Regex.Matches(reg.Groups[2].Value, @"\.(clk|clrn|prn|q)\(([^()]+)\)");
                if (ports.Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).Count() != 4)
                {
                    return null;
                }
                boundary.Add(reg.Groups[1].Value + " " + string.Join(" ", ports.Select(m => m.Value).Order(StringComparer.Ordinal)));
            }
            return boundary.Order(StringComparer.Ordinal).ToArray();
        }
        return Read(originalVqm) is { } old && Read(candidateVqm) is { } next && old.SequenceEqual(next);
    }

    internal static async Task CheckMapAsync(string run, bool remap, bool originalTried, CancellationToken token)
    {
        var prior = Path.Combine(run, "original-route");
        var before = await File.ReadAllBytesAsync(Path.Combine(prior, "studiox-clocks.sdc"), token);
        var after = await File.ReadAllBytesAsync(Path.Combine(run, "studiox-clocks.sdc"), token);
        if (!before.AsSpan().SequenceEqual(after))
        {
            throw Error("综合优化改变了原有 SDC。");
        }
        var vqm = await File.ReadAllTextAsync(Path.Combine(prior, "pins.vqm"), token);
        var next = await File.ReadAllTextAsync(Path.Combine(run, "pins.vqm"), token);
        if (remap && originalTried && vqm == next)

        {
            throw Error("组合映射未改变网表，无需重复布局。");
        }
        if (remap ? !SameBoundaries(vqm, next) : vqm != next)

        {
            throw Error("无法确认原有端口、寄存器边界或内部约束对象保持一致。");
        }
    }

    // 简报只有最差一条路径。比较用户约束下每组起点、终点、时钟方向和预算，忽略到达时间和排列顺序。
    internal static HashSet<string> Budgets(IEnumerable<string> lines, string kind, bool portOnly)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;
        foreach (var line in lines)
        {
            if (!line.StartsWith(kind + " ", StringComparison.Ordinal))
            {
                continue;
            }
            var match = Regex.Match(line, @"^\w+\s+(-?\d+(?:\.\d+)?), (.+ to .+, clock .+ -?\d+(?:\.\d+)?), Arr\s+-?\d+(?:\.\d+)?, Req\s+-?\d+(?:\.\d+)?\s*$");
            if (!match.Success || ++count >= PathLimit)

            {
                throw Error("无法完整核对路径预算或报告已达到条数上限。");
            }
            var key = match.Groups[2].Value;
            // 仅无内部对象引用时允许时钟使能资源移动。位置编号并非 RTL 寄存器名。
            if (portOnly)

            {
                key = Regex.Replace(key, @"(?<= to )clken_ctrl_X\d+_Y\d+_N\d+(?=, clock )", "clken_ctrl");
            }
            result.Add(key);
        }
        if (count == 0)
        {
            throw Error($"缺少 {kind} 的实际时序路径。");
        }
        return result;
    }

    internal static void CheckRoute(string run, bool portOnly, string log)
    {
        var prior = Path.Combine(run, "original-route");
        var warning = Regex.Match(log, @"(?im)^\s*(?:warn(?:ing)?|critical warning):[^\r\n]+");
        if (warning.Success)
        {
            throw Error("优化布局产生工具警告。" + warning.Value.Trim());
        }
        var priorLog = File.ReadAllText(Path.Combine(prior, "supra.log"));
        if (Regex.IsMatch(priorLog, @"(?im)^\s*warn(?:ing)?:[^\r\n]*(?:\[get_|SDC|constraint|can\s*not find)"))

        {
            throw Error("原布局存在时序约束告警，不能确认约束对象。");
        }
        string[] Read(string dir, string name)
        {
            var path = PathBoundary.Resolve(dir, name);
            if (!File.Exists(path) || new FileInfo(path).Length is <= 0 or > 32 * 1024 * 1024)

            {
                throw Error($"缺少完整的端点报告 {path}");
            }
            return File.ReadAllLines(path);
        }
        const string pads = "alta_db/alta.termmap";
        if (!Read(prior, pads).Order(StringComparer.Ordinal).SequenceEqual(Read(run, pads).Order(StringComparer.Ordinal)))

        {
            throw Error("优化前后封装脚绑定不一致。");
        }
        foreach (var file in Reports)
        {
            var kind = file.EndsWith("setup.rpt", StringComparison.Ordinal) ? "Setup" : "Hold";
            var before = Budgets(Read(prior, file), kind, portOnly);
            var after = Budgets(Read(run, file), kind, portOnly);
            if (!before.SetEquals(after))

            {
                throw Error($"{kind} 路径端点、时钟方向或预算改变。\n" +
                                    string.Join("\n", before.Except(after).Concat(after.Except(before)).Take(3)));
            }
        }
    }

    private static StudioXException Error(string message) => new("AG32_LOGIC_TIMING", message);
}
