namespace StudioX.Engine;

using StudioX.Foundation;

/// <summary>根据原始诊断区分连接和写入故障；只有明确未完成连接的失败可考虑重连。</summary>
public static class OpenOcdDownloadDiagnostics
{
    public const string ConnectionBegin = "STUDIOX_CONNECT_BEGIN";
    public const string ConnectionReady = "STUDIOX_CONNECT_READY";
    public const string FlashWriteBegin = "STUDIOX_FLASH_WRITE_BEGIN";

    /// <summary>只用于内置 AG32 双映像流程；固定探针序列号，避免重连时选中另一台设备。</summary>
    public static bool CanRetryConnection(DownloadPreparation preparation, ProcessResult result)
    {
        var text = result.StandardOutput + "\n" + result.StandardError;
        return preparation.Configuration.Device.Id == "AG32VF303CCT6" && preparation.Images.Count == 2 &&
            preparation.Images[0].Preview.Role == "application" && preparation.Images[1].Preview.Role == "pin-mapping" &&
            preparation.Options.ProbeId is "cmsis-dap" or "agm-blaster" && !string.IsNullOrWhiteSpace(preparation.Options.Serial) &&
            result.ExitCode == 1 && !result.TimedOut && !result.OutputTruncated &&
            HasLine(text, ConnectionBegin) && !text.Contains(ConnectionReady, StringComparison.Ordinal) &&
            !text.Contains(FlashWriteBegin, StringComparison.Ordinal) &&
            !text.Contains("STUDIOX_VERIFY_", StringComparison.Ordinal) &&
            !text.Contains("STUDIOX_DOWNLOAD_VERIFIED", StringComparison.Ordinal) &&
            !ContainsAny(text, "auto erase enabled", "wrote ", "verified ", "Assertion failed", "read protection", "Expected AG32") &&
            ContainsAny(text, "Error connecting DP: cannot read IDR", "unable to find a matching CMSIS-DAP device");
    }

    internal static string FailureSummary(DownloadConfiguration configuration, string log, bool timedOut, bool verificationFailed)
    {
        if (!Stm32SwdPolicy.Applies(configuration))

        {
            return FailureSummary(log);
        }

        // 目标保护和写入阶段的错误优先于 OpenOCD 退出时附带的连接报错。
        if (TargetFailure(log) is { } targetFailure)

        {
            return targetFailure + "。已在擦写前停止";
        }
        if (timedOut)

        {
            return "下载超时，未确认完整写入和校验。请检查供电、SWD 连接及日志中最后完成的步骤";
        }
        if (ContainsAny(log, "read protection enabled", "Assertion failed"))

        {
            return FailureSummary(log);
        }
        if (ContainsAny(log, "failed erasing sectors", "failed writing file", "error writing to flash", "flash write failed"))

        {
            return "Flash 擦写失败，固件可能不完整。请检查写保护、供电和 Flash 布局";
        }
        if (ContainsAny(log, "diff 0 address", "verify failed", "verify_image: read failed"))

        {
            return "固件校验失败，请核对 Flash 地址、读保护和 SWD 连接";
        }
        if (Stm32SwdPolicy.Diagnose(configuration, log) is { } diagnosis)

        {
            return diagnosis.Advice.TrimEnd('。');
        }
        return verificationFailed ? "未取得完整映像的校验证据，请检查原始下载日志" : FailureSummary(log);
    }

    public static string FailureSummary(string log)
    {
        // 保留全部原始日志；摘要用于状态栏和 MCP，让 exit=1 对应到实际失败原因。
        if (ContainsAny(log, "could not read product string", "error reading USB data", "error writing USB data", "LIBUSB_ERROR"))
        {
            return "烧录器 USB 通信失败，请检查 USB 连接、驱动及其它调试软件占用";
        }
        if (ContainsAny(log, "unable to find a matching CMSIS-DAP device"))
        {
            return "未找到匹配的 CMSIS-DAP，请检查连接、驱动及所设序列号";
        }
        if (ContainsAny(log, "Error connecting DP: cannot read IDR", "Unable to execute DAP queue"))
        {
            return "DAP 与目标通信失败，请检查目标供电、SWD 接线，或降低下载速度";
        }
        if (TargetFailure(log) is { } targetFailure)
        {
            return targetFailure + "。已在擦写前停止";
        }
        if (ContainsAny(log, "STUDIOX_DATA_FLASH"))
        {
            return "实板数据区与应用 Flash 重叠或边界无法确认，已在擦写前停止。请核对 Data Flash 配置";
        }
        if (ContainsAny(log, "Assertion failed"))
        {
            return "OpenOCD 异常退出，写入状态未确认，请查看原始日志";
        }
        if (ContainsAny(log, "read protection enabled"))
        {
            return "目标已启用读保护，下载已停止";
        }
        if (ContainsAny(log, "Expected AG32", "AG32 logic layout differs"))
        {
            return "目标型号、Flash 容量或逻辑区布局与工程不匹配";
        }
        return "请查看 OpenOCD 日志";
    }

    public static string? TargetFailure(string log)
    {
        if (ContainsAny(log, "STUDIOX_STM32_VOS"))

        {
            return "STM32L5/U3 未能进入擦写所需的电压档位 Range 1，请检查供电、复位和探针连接";
        }
        if (ContainsAny(log, "STUDIOX_STM32_DBANK"))

        {
            return "固件的 Flash 布局与实板 DBANK 不符，请按实板配置检查链接脚本的第二段装载地址";
        }
        if (ContainsAny(log, "STUDIOX_STM32_TZEN"))

        {
            return "实板启用了 TrustZone，当前仅支持未启用 TrustZone 的普通单映像工程";
        }
        if (ContainsAny(log, "STUDIOX_STM32_RDP"))

        {
            return "实板读保护不符合 RDP 0 级要求，IDE 不会自动解锁或修改选项字节";
        }
        if (ContainsAny(log, "STUDIOX_TARGET_READ"))

        {
            return "无法读取目标身份、容量或选项，请检查供电、SWD、保护状态和接口速度";
        }
        if (ContainsAny(log, "STUDIOX_TARGET_MISMATCH", "Expected STM32"))

        {
            return "实板芯片身份、容量或 Flash 地址与工程不符，请核对芯片丝印、完整料号和烧录器序列号";
        }
        return null;
    }

    private static bool HasLine(string text, string marker) => text.Split('\n').Any(line => line.Trim() == marker);

    private static bool ContainsAny(string text, params string[] values) =>
        values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));
}
