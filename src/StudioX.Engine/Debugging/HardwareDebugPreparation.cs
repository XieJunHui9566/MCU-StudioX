namespace StudioX.Engine.Debugging;

using StudioX.Foundation;

public sealed record HardwareDebugPreparation(string ProjectDirectory, DownloadConfiguration Configuration, ResolvedToolset Tools, string Elf, string LogPath)
{
    internal ImportedBuildGuard? BuildGuard
    {
        get; init;
    }
    internal string ElfSha256 { get; init; } = "";

    /// <summary>仅对本次显式选择的 STM32 旧版 ST-Link 会话使用 HLA，不更改下载配置。</summary>
    public bool UseStLinkHla
    {
        get; init;
    }

    /// <summary>仅调用者显式选择时进行复位连接；常规附加不自动复位。</summary>
    public bool ConnectUnderReset
    {
        get; init;
    }
    public IProgress<DebugStartupProgress>? Progress
    {
        get; init;
    }
    public DownloadImageSnapshot? PinMapping
    {
        get; init;
    }
    public ulong ImageByteCount
    {
        get; init;
    }

    public int VerificationMinutes => (int)Stm32SwdPolicy.TransferTimeout(Configuration, ImageByteCount, 2).TotalMinutes;

    // 编译、连接窗口或 MCP 审批期间可能由另一个实例重写工程。不能用已确认的选项连接另一支探针。
    public void CheckSelection(DownloadConfiguration expected)
    {
        if (Configuration.Device.Id != expected.Device.Id || Configuration.Options != expected.Options ||
            OpenOcdDebugPlanner.ResolveProbe(Configuration) != OpenOcdDebugPlanner.ResolveProbe(expected))

        {
            throw new StudioXException("DEBUG_STALE", "确认连接后器件或烧录器设置发生变化，请重新启动调试。");
        }
    }
}
