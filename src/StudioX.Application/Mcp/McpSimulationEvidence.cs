namespace StudioX.Application.Mcp;

using System.Text;
using System.Text.RegularExpressions;
using StudioX.Application.Output;
using StudioX.Engine.Hdl;
using StudioX.Foundation;
using static McpVerificationDiagnostics;

/// <summary>区分进程成功、完整的 RTL 记录和被时长上限截断的波形。不从退出码推断断言覆盖率。</summary>
internal sealed record McpSimulationEvidence(string status, string? code = null, string? LogPath = null,
    string? VcdPath = null, McpVerificationDiagnostic? diagnostic = null)
{
    public string mode => "RTL";
    public bool Success => status == "passed";
    public string log { get; init; } = "";
    public string[] Warnings { get; init; } = [];
    public long? DurationNanoseconds
    {
        get; init;
    }
    public bool ReachedTimeLimit
    {
        get; init;
    }
    public HdlSimulationStop? StopLocation
    {
        get; init;
    }
    public decimal? NanosecondsPerTick
    {
        get; init;
    }
    public long? EndTick
    {
        get; init;
    }
    public int signalCount
    {
        get; init;
    }
    public bool signalsTruncated => signalCount > signals.Length;
    public Signal[] signals { get; init; } = [];
    internal sealed record Signal(string Name, int Width, int changes);

    internal static McpSimulationEvidence From(HdlSimulationResult result, McpSimulationOutput output, bool current)
    {
        var wave = result.Waveform;
        var error = output.FirstError;
        var (status, code, reason) =
            !current ? ("stale", "HDL_SIM_CHANGED", "仿真输入或配置已变化。") :
            error != null ? ("failed", "HDL_SIM_ERROR", error) :
            result.ReachedTimeLimit ? ("incomplete", "HDL_SIM_TIME_LIMIT", "达到仿真时长上限，不能确认 testbench 已完成。") :
            result.StopLocation?.Task != "$finish" ? ("incomplete", "HDL_SIM_NO_FINISH", "缺少可定位的 $finish，无法确认 testbench 正常结束。") :
            wave.EndTick <= 0 || !wave.Signals.Any(s => s.Changes.Length > 1) ||
            !File.Exists(result.VcdPath) || !File.Exists(result.LogPath)
                ? ("incomplete", "HDL_SIM_NO_EVIDENCE", "缺少有效波形变化或原始日志。")
                : ("passed", null, null);
        return new(status, code, result.LogPath, result.VcdPath, reason == null ? null : RtlError(result.ProjectDirectory, reason))
        {
            log = output.Tail,
            Warnings = result.Warnings.Take(5).Select(w => Clip(w, 240)).ToArray(),
            DurationNanoseconds = result.Settings.DurationNanoseconds,
            ReachedTimeLimit = result.ReachedTimeLimit,
            StopLocation = result.StopLocation,
            NanosecondsPerTick = wave.NanosecondsPerTick,
            EndTick = wave.EndTick,
            signalCount = wave.Signals.Length,
            signals = wave.Signals.Take(16).Select(s => new Signal(Clip(s.Name, 120), s.Width, s.Changes.Length)).ToArray()
        };
    }

    internal static McpSimulationEvidence Failed(string project, StudioXException error, McpSimulationOutput output)
    {
        var status = error.Code switch
        {
            "HDL_SIM_CHANGED" => "stale",
            "HDL_SIM_TIMEOUT" => "timed_out",
            "HDL_PROJECT" or "HDL_SIM_WAVE" or "HDL_SIM_CAPTURE_START" => "incomplete",
            _ => "failed"
        };
        // 失败时引擎没有结果对象。只提取引擎明确标注的本次日志，不枚举历史仿真目录。
        var path = FailureLog(project, error);
        var message = output.FirstError ?? error.Message;
        return new(status, error.Code, path, diagnostic: RtlError(project, message))
        {
            log = Clip(error.Message, 850) + "\n" + output.Tail
        };
    }

    private static string? FailureLog(string project, StudioXException error)
    {
        if (error.Code is not ("HDL_SIM_TIMEOUT" or "HDL_SIM_FAILED" or "HDL_SIM_SIGNAL"))
        {
            return null;
        }
        const string prefix = "原始日志：";
        var lines = error.Message.AsSpan().EnumerateLines();
        if (!lines.MoveNext() || !lines.MoveNext() || !lines.Current.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }
        var path = lines.Current[prefix.Length..].ToString();
        var id = Path.GetFileName(Path.GetDirectoryName(path));
        if (!Guid.TryParseExact(id, "N", out _))
        {
            return null;
        }
        var expected = PathBoundary.Resolve(project, $".build/hdl-simulation/{id}/simulation.log");
        return path == expected && File.Exists(expected) ? expected : null;
    }
}

/// <summary>同步观察每个工具输出块，保留首个错误和结尾。Icarus 的 $error 仍可返回退出码 0。</summary>
internal sealed partial class McpSimulationOutput(IProgress<string>? forward) : IProgress<string>
{
    private readonly OutputLineBuffer lines = new();
    private readonly StringBuilder tail = new();
    internal string? FirstError
    {
        get; private set;
    }
    internal string Tail => tail.ToString();

    public void Report(string value)
    {
        lock (lines)
        {
            forward?.Report(value);
            const int maximum = 1200;
            tail.Append(value.AsSpan(Math.Max(0, value.Length - maximum)));
            if (tail.Length > maximum)
            {
                tail.Remove(0, tail.Length - maximum);
            }
            if (FirstError != null)
            {
                return;
            }
            foreach (var line in lines.Append(value))
            {
                Inspect(line);
                if (FirstError != null)
                {
                    break;
                }
            }
        }
    }

    internal void Complete()
    {
        if (FirstError == null && lines.Flush() is { } last)
        {
            Inspect(last);
        }
    }

    private void Inspect(string line)
    {
        if (line.Contains("ERROR:", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("FATAL:", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("syntax error", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("assertion failed", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("fail", StringComparison.OrdinalIgnoreCase) && FailureMarker().IsMatch(line.AsSpan().TrimStart()))

        {
            FirstError = Clip(line, 480);
        }
    }

    // 自定义 assertion 的 else 分支可以只有 $display，进程仍返回 0。
    // 识别独立失败标记和非零失败计数，不能把常见的 FAILURES: 0 当成 FAIL。
    [GeneratedRegex(@"\A\[?(?:(?:test(?:bench)?|tb|assert(?:ion)?)[\s_:-]+)?fail(?:ed|ure)?(?!\s*(?:[:=]\s*)?0+\b)(?:$|[\s:\]!])|\bfail(?:ures?|ed)?\s*[:=]\s*0*[1-9]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FailureMarker();
}
