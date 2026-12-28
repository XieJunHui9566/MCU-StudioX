namespace StudioX.Engine.Hdl;

/// <summary>事件仿真的输入与运行上限；仿真时间单位固定为 ns，VCD 保留工具的实际时间精度。</summary>
public sealed record HdlSimulationSettings(int FormatVersion, string[] Sources, string[] IncludeDirectories,
    string[] Defines, string TestbenchFile, string TestbenchTop, long DurationNanoseconds = 1_000_000, int TimeoutSeconds = 120)
{
    // 一小时即使按 VCD 最细的 1 fs 记录，也能用有符号 64 位 tick 表示。
    public const long MaximumDurationNanoseconds = 3_600_000_000_000;
    public const int MaximumTimeoutSeconds = 3600;
    public const string RelativePath = ".studiox/hdl-simulation.json";
    internal const string DefaultTestbenchFile = "sim/tb_user_logic.v";
    internal const string DefaultTestbenchTop = "tb_user_logic";
    public long CaptureStartNanoseconds
    {
        get; init;
    }
    public string[]? WaveformSignals
    {
        get; init;
    }
    internal HdlSchematicSettings Inputs => new(1, Sources.Append(TestbenchFile).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        IncludeDirectories, Defines, TestbenchTop);
}
