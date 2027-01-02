namespace StudioX.Engine;

using StudioX.Foundation;

public sealed partial class OpenOcdService
{
    // 显示导入入口只检查目录。已有安装损坏时保留原始校验诊断，不自动覆盖。
    public bool NeedsGd32Driver(DownloadConfiguration configuration) =>
        configuration.VendorDriver is { IsGd32: true } && !VendorOpenOcd.Gd32(catalog.UserDataDirectory).HasInstallation;

    public Task ImportGd32DriverAsync(string builderDirectory, CancellationToken token) => Task.Run(() =>
    {
        try
        {
            VendorOpenOcd.Gd32(catalog.UserDataDirectory).ImportGd32(builderDirectory, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new StudioXException("GD32_DRIVER_IO", $"GD32 驱动导入失败。{ex.Message}", ex);
        }
    }, token);
}
