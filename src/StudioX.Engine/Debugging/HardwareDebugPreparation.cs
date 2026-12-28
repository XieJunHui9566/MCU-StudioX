namespace StudioX.Engine.Debugging;

public sealed record HardwareDebugPreparation(string ProjectDirectory, DownloadConfiguration Configuration, ResolvedToolset Tools, string Elf, string LogPath)
{
    internal string ElfSha256 { get; init; } = "";

    /// <summary>仅对本次显式选择的 F103 旧版 ST-Link 会话使用 HLA，不更改下载配置。</summary>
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
}
