namespace StudioX.Engine;

public sealed record CubeMxInspection(string Directory, string Name, string Device, string IocFile,
    string ToolchainFile, IReadOnlyList<string> ConfigurePresets)
{
    public bool PresetsPending
    {
        get; internal init;
    }
    public bool? KeepUserCode
    {
        get; init;
    }
    public string? TargetId => Stm32DownloadCatalog.FindProfile(Device)?.Id;
    public string? RecognizedDevice => TargetId ?? CubeMxDeviceCatalog.Resolve(Device)?.Id;
    public string? Core => Stm32DownloadCatalog.FindProfile(Device)?.Core ?? CubeMxDeviceCatalog.Resolve(Device)?.Core;
    public uint? FlashKiB => Stm32DownloadCatalog.FindProfile(Device)?.FlashBytes / 1024 ?? CubeMxDeviceCatalog.Resolve(Device)?.FlashKiB;
}
