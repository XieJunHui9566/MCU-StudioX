namespace StudioX.Engine.Hdl;

using System.Globalization;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>布线目录会在选版时交换。只在实际运行当下取证，不能从旧的 latest 或截断的构建日志拼接结果。</summary>
internal sealed class Ag32LayoutVerification
{
    private readonly List<(Ag32NativeTiming Timing, Ag32LayoutResult Report)> attempts = [];
    private Ag32NativeTiming? selected;

    internal void Record(int? seed, Ag32NativeTiming timing, string diagnostic)
    {
        if (seed == null || !Regex.IsMatch(diagnostic, $@"(?m)^> set_seed_rand {seed}\r?$") ||
            Regex.Count(diagnostic, @"(?m)^> place_and_route_design\b") != 1 ||
            !Regex.IsMatch(diagnostic, @"(?m)^> place_and_route_design -quiet -retry 0\r?$"))

        {
            throw new StudioXException("AG32_VERIFY", "无法确认本次布局的种子及首轮布线命令。");
        }
        var start = diagnostic.LastIndexOf("*** Post Routing Timing Report ***", StringComparison.Ordinal);
        var clock = Regex.Match(start < 0 ? "" : diagnostic[start..],
            @"User constraint:\s*([\d.]+)MHz,[^\n]*Clock:\s*pll_inst\|clkout0\b");
        decimal? mhz = decimal.TryParse(clock.Groups[1].Value, NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var frequency) ? frequency : null;
        string? error = null;
        try
        {
            timing.RequirePassing($"seed {seed}", true);
        }
        catch (StudioXException ex)
        {
            error = ex.Message;
        }
        attempts.Add((timing, new(seed.Value, false, mhz, timing.Setup, timing.Hold, timing.Covered, timing.Total,
            timing.Critical, Ag32NativeTiming.Resources(diagnostic), error)));
    }

    internal void Select(Ag32NativeTiming timing) => selected = timing;

    internal Ag32LayoutResult[] Results() => [.. attempts.Select(item =>
        item.Report with { Selected = ReferenceEquals(item.Timing, selected) })];
}
