namespace StudioX.Engine;

using StudioX.Engine.Debugging;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>仅对已核对的 STM32 目标应用随包 OpenOCD 脚本的连接约束，下载和调试共用。</summary>
public static class Stm32SwdPolicy
{
    private static string? Family(DownloadConfiguration configuration) =>
        configuration.Options.ProbeId is "stlink" or "cmsis-dap" &&
        configuration.Device.ToolsetId == CubeMxImportService.ToolsetId &&
        Stm32DebugTarget.Find(configuration.Device) is { } target ? target.DeviceId[..7] : null;

    public static bool Applies(DownloadConfiguration configuration) => Family(configuration) is not null;

    // 脚本加载后才执行 adapter speed。此时尚未运行用户的时钟配置，不能按运行时主频提速。
    public static int SpeedKhz(DownloadConfiguration configuration)
    {
        var limit = Family(configuration) switch
        {
            "STM32L0" or "STM32L1" => 300,
            "STM32L4" or "STM32L5" or "STM32U3" or "STM32U5" => 500,
            "STM32F0" or "STM32F1" or "STM32F2" or "STM32F3" => 1000,
            "STM32H7" => 1800,
            "STM32C0" or "STM32F4" or "STM32F7" or "STM32G0" or "STM32G4" or "STM32U0" => 2000,
            _ when configuration.IsPy32Pack || VendorHardware.DebugTarget(configuration.Device) is not null => 1000,
            _ => int.MaxValue
        };
        return Math.Min(limit, configuration.Options.SpeedKhz);
    }

    public static bool SupportsHla(DownloadConfiguration configuration) =>
        configuration.Options.ProbeId == "stlink" && Applies(configuration);

    // 低速链路按映像有效字节预留传输与协议开销（每字节预算 32 个时钟，另留一分钟）。
    // 不使用带调试符号的 ELF 文件大小，不延长其他平台或普通调试命令的等待时间。
    public static TimeSpan TransferTimeout(DownloadConfiguration configuration, ulong imageBytes, int minimumMinutes)
    {
        if (!Applies(configuration))
        {
            return TimeSpan.FromMinutes(minimumMinutes);
        }
        var clocksPerMinute = Math.Max(100, SpeedKhz(configuration)) * 60000d;
        return TimeSpan.FromMinutes(Math.Clamp(1 + Math.Ceiling(imageBytes * 32d / clocksPerMinute), minimumMinutes, 30));
    }

    // stm32h7x.cfg 在 examine-end 通过 AXI 访问 DBGMCU，拉低 NRST 时该路径不可用。
    public static bool SupportsReset(DownloadConfiguration configuration) =>
        configuration.Options.ProbeId == "stlink" && Family(configuration) is not (null or "STM32H7");

    public static string InterfaceScript(DownloadConfiguration configuration, DebugProbeDefinition probe, bool? useStLinkHla = null)
    {
        if (!(useStLinkHla ?? configuration.Options.UseStLinkHla))
        {
            return probe.InterfaceScript;
        }
        if (!SupportsHla(configuration) || probe is not { Id: "stlink", Transport: "swd", InterfaceScript: "interface/stlink.cfg" })

        {
            throw new StudioXException("DOWNLOAD_OPTIONS", "旧版 ST-Link 兼容模式需要已核对的 STM32 目标与 ST-Link SWD 接口。");
        }
        return "interface/stlink-hla.cfg";
    }

    public static (string Code, string Advice)? Diagnose(DownloadConfiguration configuration, string log,
        bool underReset = false, bool? useStLinkHla = null)
    {
        if (!Applies(configuration))
        {
            return null;
        }
        var stLink = configuration.Options.ProbeId == "stlink";
        var name = stLink ? "ST-Link" : "CMSIS-DAP";
        var prefix = stLink ? "DEBUG_STLINK_" : "DEBUG_DAP_";
        bool Has(string marker) => log.Contains(marker, StringComparison.OrdinalIgnoreCase);
        // HLA 启动成功也会打印 DEPRECATED，不能据此切换驱动。
        if (stLink && !(useStLinkHla ?? configuration.Options.UseStLinkHla) &&
            Has("The firmware in the ST-Link adapter only supports deprecated HLA"))

        {
            return (prefix + "FIRMWARE", "探针固件仅支持旧版接口。请勾选「旧版 ST-Link 兼容模式」重试，或更新探针固件。");
        }
        if (Has("UNEXPECTED idcode") || Has("does not match expected id") || Has("unexpected DPIDR"))

        {
            return (prefix + "ID", "SWD 调试端口标识与当前目标不符。请核对芯片丝印、选定型号和实际连接的板卡，未跳过身份检查。");
        }
        var usb = (prefix + "USB", $"无法访问 {name}。请检查 USB 连接、驱动和已选序列号，并关闭占用探针的软件。");
        if (Has("LIBUSB_ERROR") || Has("no device found") || Has("unable to find a matching " + name) ||
            Has("unable to open " + name) || Has("error reading USB data") || Has("error writing USB data"))

        {
            return usb;
        }
        if (Has("unable to connect to the target") || Has("examination failed") || Has("target not examined") ||
            Has("cannot read IDR") || Has("unable to read IDCODE") || Has("target not halted") || Has("reset failed") ||
            Has("Error connecting DP") || Has("CMSIS-DAP: failed to connect"))
        {
            var speed = SpeedKhz(configuration);
            var slower = speed > 400 ? "可将速度降至 400 kHz。" : speed > 100 ? "可将速度降至 100 kHz。" : "";
            var reset = !SupportsReset(configuration) ? "" : underReset ? "已选择复位连接，请核对 NRST 接线。" :
                "若程序关闭了 SWD，请接好 NRST 后在调试中勾选「复位连接」重试。";
            return (prefix + "SWD", $"{name} 未能识别或暂停目标。请检查目标供电、共地、SWDIO 和 SWCLK。" + slower + reset);
        }
        // 更具体的目标错误后可能仅追加 open failed。
        return Has("Error: open failed") ? usb : null;
    }
}
