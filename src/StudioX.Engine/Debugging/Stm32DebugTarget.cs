namespace StudioX.Engine.Debugging;

using StudioX.Packages;

/// <summary>与下载共用精确器件目录；完整订货后缀不影响内核选择，不凭 STM32 前缀放行未知芯片。</summary>
public static class Stm32DebugTarget
{
    public static DebugTargetProfile? Find(DeviceDefinition device)
    {
        var profile = Stm32DownloadCatalog.FindProfile(device.Id);
        if (profile is null || device.Architecture != "arm" || profile.Architecture != device.Architecture ||
            profile.FlashOrigin != device.FlashOrigin || profile.FlashBytes != device.FlashBytes ||
            profile.RamOrigin != device.RamOrigin || profile.RamBytes != device.RamBytes ||
            CubeMxDeviceCatalog.Resolve(device.Id) is not null &&
            (device.OpenOcd?.TargetScript != "" || device.ToolsetId != CubeMxImportService.ToolsetId ||
             device.CompilerId != CubeMxImportService.CompilerId || device.ToolsetVersion != CubeMxImportService.ToolsetVersion))
        {
            return null;
        }
        // 内核与硬件 FPU 来自核准型号。软浮点 ABI 只改变调用约定，不能用它判断硬件能力。
        if (profile.Core is not ("Cortex-M0" or "Cortex-M0+" or "Cortex-M3" or "Cortex-M4" or "Cortex-M7" or "Cortex-M33") ||
            profile.HasFpu && profile.Core is not ("Cortex-M4" or "Cortex-M7" or "Cortex-M33"))
        {
            return null;
        }
        const string option = "-mcpu=";
        foreach (var flag in device.CpuFlags)
        {
            if (!flag.StartsWith(option, StringComparison.Ordinal))
            {
                continue;
            }
            // GCC 允许 cortex-m4+nofp 等扩展选项，核对内核名时只去掉显式扩展。
            var cpu = flag.AsSpan(option.Length);
            var suffix = cpu.IndexOf('+');
            if (!(suffix < 0 ? cpu : cpu[..suffix]).Equals(profile.GccCpu, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }
        return new(profile.Id, profile.Core, profile.HasFpu);
    }
}
