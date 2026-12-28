namespace StudioX.Engine;

/// <summary>按已核对的 .ioc 料号读取内置器件表，不加载下载器设置或推断实际 Bank 布局。</summary>
public sealed partial record CubeMxIdentity
{
    public sealed record MemoryProfile(string Architecture, uint FlashOrigin, uint FlashBytes, string? FlashLayout,
        uint RamOrigin, uint RamBytes);

    public MemoryProfile? DeclaredMemory()
    {
        if (Stm32DownloadCatalog.FindProfile(Device) is not { } profile)
        {
            return null;
        }
        var layout = CubeMxDeviceCatalog.Resolve(Device) switch
        {
            { Split: true } => "split",
            { SelectableBanks: true } => "dependsOnDbank",
            _ => null
        };
        return new(profile.Architecture, profile.FlashOrigin, profile.FlashBytes, layout, profile.RamOrigin, profile.RamBytes);
    }
}
