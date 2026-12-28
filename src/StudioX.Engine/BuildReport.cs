namespace StudioX.Engine;

public sealed record BuildReport(bool Success, string Log, IReadOnlyList<string> Artifacts, string? LogPath = null, int? ExitCode = null, bool TimedOut = false)
{
    // Zephyr 没有持久的下载凭据。仅供同一次构建的离线检查使用，不扩展对外报告或下载能力。
    internal (string Source, string ElfSha256)? ZephyrEvidence
    {
        get; init;
    }

    public string Summary => $"{(Success ? "编译成功" : "编译失败")}，退出代码：{(ExitCode is { } code ? code.ToString(System.Globalization.CultureInfo.InvariantCulture) : "不可用")}{(TimedOut ? "（工具执行超时）" : "")}";
}
