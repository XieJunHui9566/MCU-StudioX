namespace StudioX.Application.Output;

using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>只解析显示信息；构建成败始终取实际构建报告，不由日志关键字决定。</summary>
public static partial class BuildOutputParser
{
    public static OutputTone Tone(string text)
    {
        if (text.Length >= 10 && text[0] == '[' && text[3] == ':' && HostTimestamp().IsMatch(text))
        {
            text = text[10..];
        }
        text = text.TrimStart();
        if (text.StartsWith("[失败]", StringComparison.Ordinal))
        {
            return OutputTone.Error;
        }
        if (text.StartsWith("[取消]", StringComparison.Ordinal))
        {
            return OutputTone.Warning;
        }
        if (text.StartsWith("[成功]", StringComparison.Ordinal))
        {
            return OutputTone.Success;
        }
        if (text.StartsWith("[进度]", StringComparison.Ordinal) || text.StartsWith("[阶段]", StringComparison.Ordinal))
        {
            return OutputTone.Information;
        }
        // 常规进度行跳过整组工具正则。编译器诊断和没有冒号的链接错误仍优先于进度。
        if (text.Contains("undefined reference to", StringComparison.Ordinal))
        {
            return OutputTone.Error;
        }
        if (text.StartsWith('[') && !text.Contains(':'))
        {
            return TryMeasure(text, out _, out _, out _) ? OutputTone.Information : OutputTone.Normal;
        }
        if (Error().IsMatch(text) || IdfError().IsMatch(text) || FailedOperation().IsMatch(text) ||
            text.StartsWith("FAILED:", StringComparison.Ordinal) ||
            text.StartsWith("ninja: build stopped", StringComparison.Ordinal))
        {
            return OutputTone.Error;
        }
        if (Warning().IsMatch(text) || IdfWarning().IsMatch(text) || text.StartsWith("警告", StringComparison.Ordinal) ||
            CancelledOperation().IsMatch(text))
        {
            return OutputTone.Warning;
        }
        if (SuccessfulOperation().IsMatch(text) || text.StartsWith("ninja: no work to do", StringComparison.Ordinal))
        {
            return OutputTone.Success;
        }
        if (TryMeasure(text, out _, out _, out _) || text.StartsWith("-- ", StringComparison.Ordinal) ||
            text.StartsWith("配置 ", StringComparison.Ordinal) || text.StartsWith("编译 ", StringComparison.Ordinal) || text.StartsWith("编译固件", StringComparison.Ordinal) ||
            text.StartsWith("检查开发环境", StringComparison.Ordinal) || text.StartsWith("校验开发环境", StringComparison.Ordinal) ||
            text.StartsWith("构建日志：", StringComparison.Ordinal))
        {
            return OutputTone.Information;
        }
        return OutputTone.Normal;
    }

    public static OutputMeasurement? Measure(string text) =>
        TryMeasure(text, out var done, out var total, out var percent) ? new(done, total, percent) : null;

    private static bool TryMeasure(string text, out long done, out long total, out bool percent)
    {
        done = total = 0;
        percent = false;
        var value = text.AsSpan().Trim();
        if (value.StartsWith("[MX251] ", StringComparison.Ordinal))
        {
            foreach (var phase in Mx251Stage().EnumerateMatches(value))
            {
                value = value[phase.Length..];
                break;
            }
        }
        if (value.StartsWith("校验开发环境组件 ", StringComparison.Ordinal))
        {
            var match = ComponentCount().Match(value.ToString());
            return match.Success &&
                long.TryParse(match.Groups["done"].ValueSpan, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out done) &&
                long.TryParse(match.Groups["total"].ValueSpan, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out total) &&
                total > 0 && done <= total;
        }
        if (value.Length < 4 || value[0] != '[')
        {
            return false;
        }
        var end = value.IndexOf(']');
        if (end < 3 || end + 1 < value.Length && !char.IsWhiteSpace(value[end + 1]))
        {
            return false;
        }
        var field = value[1..end];
        if (field[^1] == '%')
        {
            percent = true;
            total = 100;
            return field.Length <= 4 && TryCount(field[..^1], out done) && done <= total;
        }
        var slash = field.IndexOf('/');
        return slash > 0 && TryCount(field[..slash], out done) && TryCount(field[(slash + 1)..], out total) &&
            total > 0 && done <= total;
    }

    private static bool TryCount(ReadOnlySpan<char> digits, out long value)
    {
        value = 0;
        // 数值解析允许结尾的 NUL，工具的进度字段只允许十进制数字。
        return !digits.Contains('\0') &&
            long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    public static string? Stage(string text)
    {
        if (!text.AsSpan().TrimStart().StartsWith("[MX251] ", StringComparison.Ordinal))
        {
            return null;
        }
        var match = Mx251Stage().Match(text.Trim());
        return match.Success ? string.Concat("MX251 · ", match.Groups["phase"].ValueSpan.Trim()) : null;
    }

    [GeneratedRegex(@"^\[MX251\] (?<phase>[^\[\r\n]+)(?=\[\d+/\d+\]|$)", RegexOptions.CultureInvariant)] private static partial Regex Mx251Stage();

    [GeneratedRegex(@"^\[\d{2}:\d{2}:\d{2}\]\s*", RegexOptions.CultureInvariant)] private static partial Regex HostTimestamp();
    [GeneratedRegex(@"(?:^|\s)(?:fatal\s+)?error(?:\s+[A-Z]*\d+)?\s*:|^FATAL:|^CMake Error(?:\s|:)|\b(?:\w*Exception|\w+Error):", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Error();
    [GeneratedRegex(@"(?:^|\s)warning(?:\s+[A-Z]*\d+)?\s*:|^CMake Warning(?:\s|:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Warning();
    [GeneratedRegex(@"^E \(\d+\) \S+:", RegexOptions.CultureInvariant)] private static partial Regex IdfError();
    [GeneratedRegex(@"^W \(\d+\) \S+:", RegexOptions.CultureInvariant)] private static partial Regex IdfWarning();
    [GeneratedRegex(@"^(?:编译|映射编译|验证副本编译|CMake 配置|RTL 仿真|Verilog 综合|引脚映射编译|升级副本验证|PC 构建|STC(?: ISP)? 下载|STC 仿真监控下载)失败|^STC ISP (?:未完成|等待或写入超时)", RegexOptions.CultureInvariant)] private static partial Regex FailedOperation();
    [GeneratedRegex(@"^(?:编译|映射编译|验证副本编译|CMake 配置|Verilog 综合|PC 构建|STC(?: ISP)? 下载|STC 仿真监控下载|Mon51 用户程序下载)成功|^RTL 仿真完成", RegexOptions.CultureInvariant)] private static partial Regex SuccessfulOperation();
    [GeneratedRegex(@"^(?:编译|验证|CMake 配置|RTL 仿真|Verilog 综合|引脚映射编译|升级副本验证|PC 构建|STC(?: ISP)? 下载|STC 仿真监控下载)已取消", RegexOptions.CultureInvariant)] private static partial Regex CancelledOperation();
    [GeneratedRegex(@"^校验开发环境组件 .*?\d%[（(](?<done>[\d,]+)/(?<total>[\d,]+)[）)]", RegexOptions.CultureInvariant)] private static partial Regex ComponentCount();
}
