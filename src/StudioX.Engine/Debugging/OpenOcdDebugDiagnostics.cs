namespace StudioX.Engine.Debugging;

using StudioX.Foundation;

/// <summary>OpenOCD 监听端口成功并不代表目标已识别；保留目标检查的原始错误。</summary>
public static class OpenOcdDebugDiagnostics
{
    /// <summary>只解释启动阶段的 OpenOCD 输出。端口、工具启动和取消等错误保留原分类。</summary>
    public static StudioXException? F103StLinkFailure(string log, bool useHla, bool underReset, Exception cause)
    {
        bool Has(string marker) => log.Contains(marker, StringComparison.OrdinalIgnoreCase);
        StudioXException Failure(string code, string advice) =>
            new(code, advice + "\nOpenOCD 原始输出\n" + log.TrimEnd(), cause);

        // HLA 启动成功也会打印 DEPRECATED 警告。只有驱动明确报告旧固件时才建议切换。
        if (!useHla && Has("The firmware in the ST-Link adapter only supports deprecated HLA"))

        {
            return Failure("DEBUG_STLINK_FIRMWARE", "探针固件仅支持旧版接口。请勾选「旧版 ST-Link 兼容模式」重试，或更新探针固件。");
        }
        if (Has("UNEXPECTED idcode") || Has("does not match expected id") || Has("unexpected DPIDR"))

        {
            return Failure("DEBUG_STLINK_ID", "SWD 调试端口标识与当前目标不符。请核对芯片丝印、选定型号和实际连接的板卡，未跳过身份检查。");
        }
        const string usbAdvice = "无法访问 ST-Link。请检查 USB 连接、驱动和已选序列号，并关闭占用探针的软件。";
        if (Has("LIBUSB_ERROR") || Has("no device found") || Has("unable to find a matching ST-Link") ||
            Has("error reading USB data") || Has("error writing USB data"))

        {
            return Failure("DEBUG_STLINK_USB", usbAdvice);
        }
        if (Has("unable to connect to the target") || Has("examination failed") || Has("target not examined") ||
            Has("cannot read IDR") || Has("unable to read IDCODE") || Has("target not halted") || Has("reset failed"))

        {
            return Failure("DEBUG_STLINK_SWD",
                            "ST-Link 未能识别或暂停目标。请检查目标供电、共地、SWDIO (PA13) 和 SWCLK (PA14)，可将速度降至 400 kHz。" +
                            (underReset ? "已选择复位连接，请核对 NRST 接线。" : "若程序关闭了 SWD，请接好 NRST 后勾选「复位连接」重试。"));
        }
        // HLA 在更具体的目标错误之后也可能仅追加 open failed。
        return Has("Error: open failed") ? Failure("DEBUG_STLINK_USB", usbAdvice) : null;
    }

    public static StudioXException? TargetExaminationFailure(string line)
    {
        if ((line.StartsWith("Error:", StringComparison.Ordinal) || line.StartsWith("Warn :", StringComparison.Ordinal)) &&
            (line.Contains("examination failed", StringComparison.OrdinalIgnoreCase) || line.Contains("Target not examined yet", StringComparison.Ordinal)))
        {
            return new("DEBUG_TARGET_EXAMINE", "OpenOCD 无法识别目标内核。请检查 SWDIO、SWCLK、GND、供电及复位状态。\n原始诊断：" + line);
        }
        return null;
    }
}
