namespace StudioX.Application;

using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

public sealed partial class DebugSessionService
{
    public bool IsHardware
    {
        get; private set;
    }
    public string? SessionLogPath
    {
        get; private set;
    }
    public string? HardwareTargetName
    {
        get; private set;
    }
    public DebugTargetProfile? HardwareTarget
    {
        get; private set;
    }
    private string ModeSuffix => IsHardware ? "（实机）" : "（模拟）";
    public async Task StartHardwareAsync(HardwareDebugPreparation preparation, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        if (IsActive)
        {
            gate.Release();
            throw Error("调试会话已经启动。");
        }
        try
        {
            if (!string.Equals(ProjectDirectory, preparation.ProjectDirectory, StringComparison.OrdinalIgnoreCase))
            {
                throw Error("调试准备与当前工程不一致。");
            }
            var probe = OpenOcdDebugPlanner.ResolveProbe(preparation.Configuration);
            HardwareTarget = OpenOcdDebugPlanner.ResolveTarget(preparation.Configuration);
            IsHardware = true;
            peripheralDeviceId = preparation.Configuration.Device.Id;
            SessionLogPath = preparation.LogPath;
            HardwareTargetName = probe.DisplayName + " / " + preparation.Configuration.Device.Id;
            SetState(DebugState.Starting, "检查本地 ELF 源码符号，随后连接 " + probe.DisplayName + " 并核对板上固件…");
            bound.Clear();
            pauseRequested = false;
            breakpoints = breakpoints.Where(b => !b.SessionOnly).Select(Unbound).ToArray();
            var (transport, plan) = await GdbProcessTransport.StartAsync(preparation, token);
            var current = transport.Adapter;
            adapter = current;
            current.Trace += Trace;
            foreach (var command in plan.AttachCommands)
            {
                if (command.Contains("monitor verify_image ", StringComparison.Ordinal))
                {
                    preparation.Progress?.Report(new("verify", $"只读校验板上映像与 ELF，最多等待 {preparation.VerificationMinutes} 分钟，可取消。"));
                    // GDB 还有独立的远端应答超时。仅在完整读回阶段放宽，失败会结束会话。
                    var swd = Stm32SwdPolicy.Applies(preparation.Configuration);
                    if (swd)
                    {
                        await current.SendAsync(FormattableString.Invariant($"-gdb-set remotetimeout {preparation.VerificationMinutes * 60}"), token);
                    }
                    await VerifyImageAsync(current, command, preparation, token);
                    if (swd)
                    {
                        await current.SendAsync("-gdb-set remotetimeout 60", token);
                    }
                    preparation.Progress?.Report(new("verify", "板上映像与本次 ELF 完整校验一致。", true));
                }
                else if (command.Contains("monitor studiox_check_target", StringComparison.Ordinal))
                {
                    preparation.Progress?.Report(new("target", "读取目标身份与容量，核对当前工程的精确型号。"));
                    try
                    {
                        await current.SendAsync(command, token);
                    }
                    catch (StudioXException ex) when (ex.Code == "GDB_COMMAND")
                    {
                        var log = MonitorDiagnostics(ex, preparation.LogPath, "monitor studiox_check_target");
                        if (OpenOcdDownloadDiagnostics.TargetFailure(log) is not { } reason)

                        {
                            throw;
                        }
                        throw new StudioXException("DEBUG_TARGET_CHECK", $"{reason}。原始日志：{preparation.LogPath}", ex);
                    }
                    preparation.Progress?.Report(new("target", "目标身份与容量检查通过。", true));
                }
                else
                {
                    await current.SendAsync(command, token);
                }
            }
            if (preparation.PinMapping is { } mapping)
            {
                await VerifyImageAsync(current, PinMappingVerifyCommand(preparation.ProjectDirectory, mapping),
                    preparation with
                    {
                        ImageByteCount = mapping.VerificationBytes
                    }, token);
                Trace("板上引脚映射镜像与当前 .ve 构建产物完整校验一致；未下载映射。");
            }
            preparation.Progress?.Report(new("snapshot", "映像一致性已通过，读取暂停快照。"));
            recordPump ??= ReadRecordsAsync();
            receiver = record => records.Writer.TryWrite((current, record));
            current.RecordReceived += receiver;
            for (var i = 0; i < breakpoints.Length; i++)
            {
                breakpoints[i] = await BindAsync(breakpoints[i], token);
            }
            Snapshot = NormalizeSnapshot(await current.ReadAsync(watches, 0, token));
            // 只有映像校验通过后才发布只读采样入口；地址随会话失效。
            var header = new byte[6];
            using (var elfStream = File.OpenRead(preparation.Elf))
            {
                await elfStream.ReadExactlyAsync(header, token);
            }
            if (!header.AsSpan(0, 4).SequenceEqual(new byte[] { 0x7f, 0x45, 0x4c, 0x46 }) || header[5] is not (1 or 2))
            {
                throw Error("ELF 字节序无效。");
            }
            plotLittleEndian = header[5] == 1;
            plotRamOrigin = preparation.Configuration.Device.RamOrigin;
            plotRamBytes = preparation.Configuration.Device.RamBytes;
            plotTransport = transport;
            PlotSessionId = Guid.NewGuid();
            Trace("实机会话：" + HardwareTargetName + "。板上映像与当前 ELF 校验一致；未下载。日志：" + SessionLogPath);
            SetState(DebugState.Stopped, "已连接并暂停 · 实机固件校验通过");
        }
        catch (Exception ex)
        {
            Trace(ex.ToString());
            try
            {
                await ReleaseAdapterAsync();
            }
            catch (Exception cleanup)
            {
                Trace("连接失败后的清理：" + cleanup);
            }
            Snapshot = DebugSnapshot.Empty;
            SetState(DebugState.Faulted, "实机连接失败：" + ex.Message);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }
    private string NormalizeSource(string file)
    {
        if (ProjectDirectory is null || string.IsNullOrWhiteSpace(file))
        {
            return file;
        }
        file = DecodeSourcePath(file);
        return (Path.IsPathRooted(file) ? Path.GetRelativePath(ProjectDirectory, file) : file).Replace('\\', '/');
    }
    private string DecodeSourcePath(string file) => HardwareTarget?.IsAg32 == true && ProjectDirectory is { } project
        ? MiRecord.DecodeWindowsFilePath(file, project)
        : file;

    private static string MonitorDiagnostics(StudioXException failure, string logPath, string command)
    {
        // MI 的 ^error 常只有「monitor command failed」；只有原始会话输出能区分传输失败和逐字节差异。
        var diagnostics = failure.Message;
        try
        {
            if (File.Exists(logPath))
            {
                var text = File.ReadAllText(logPath);
                var marker = text.LastIndexOf(command, StringComparison.Ordinal);
                if (marker >= 0)
                {
                    diagnostics += "\n" + text[marker..];
                }
            }
        }
        catch (IOException)
        { /* 日志读取失败时保留未确认结论及原始异常。 */
        }
        catch (UnauthorizedAccessException)
        { /* 同上。 */
        }
        return diagnostics;
    }

    internal static StudioXException ExplainImageVerificationFailure(StudioXException failure, string logPath)
    {
        var diagnostics = MonitorDiagnostics(failure, logPath, "monitor verify_image ");
        var usbFailure = new[] { "error reading USB data", "error writing USB data", "CMD_INFO failed", "CMD_CONNECT failed",
            "CMD_DISCONNECT failed", "LIBUSB_ERROR", "could not read product string", "error reading adapter response" }
            .Any(marker => diagnostics.Contains(marker, StringComparison.OrdinalIgnoreCase));
        if (usbFailure)
        {
            return new("DEBUG_IMAGE_VERIFY_TRANSPORT", "调试探针的 USB 通信中断，固件校验未完成；本次无法判断板上固件是否匹配。请检查探针供电和 USB 连接。原始日志：" + logPath, failure);
        }
        if (diagnostics.Contains("diff 0 address 0x", StringComparison.OrdinalIgnoreCase))
        {
            return new("DEBUG_IMAGE_MISMATCH", "板上读回的固件字节与当前 ELF 不一致。请先确认探针连接稳定，再决定是否下载当前固件。原始日志：" + logPath, failure);
        }
        return new("DEBUG_IMAGE_VERIFY", "固件校验未完成，无法判断是映像不同还是通信故障。请查看 OpenOCD 原始日志：" + logPath, failure);
    }
    private DebugSnapshot NormalizeSnapshot(DebugSnapshot value) => value with { Frames = value.Frames.Select(f => f with { File = NormalizeSource(f.File) }).ToArray() };
}
