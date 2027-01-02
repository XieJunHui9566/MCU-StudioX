namespace StudioX.Engine.Debugging;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using StudioX.Foundation;

/// <summary>拥有 OpenOCD 和 MI 子进程；响应按 token 配对，通知异步交给应用层。</summary>
public sealed class GdbProcessTransport : IGdbMiTransport
{
    private readonly ConcurrentDictionary<int, TaskCompletionSource<string>> pending = new();
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly List<Task> readers = [];
    private readonly List<IDisposable> toolLeases = [];
    private ProbeLease? lease;
    private ToolWorkspace? imageWorkspace;
    private IDisposable? imageLease;
    private IDisposable? boardLease;
    private readonly ProcessJob job;
    private readonly StreamWriter log;
    private readonly object logSync = new();
    private StringBuilder? swdStartup;
    private TimeSpan verificationTimeout = TimeSpan.FromMinutes(2);
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource resetReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool waitingForReset;
    private IProgress<DebugStartupProgress>? progress;
    private readonly TaskCompletionSource tclReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private OpenOcdMemoryClient? memoryClient;
    private int tclPort;
    public async Task<byte[]> ReadPlotMemoryAsync(uint address, int count, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        if (closing || faulted != 0)
        {
            throw new IOException("调试会话已结束。");
        }
        // 只有绘图时才打开 Tcl socket；老工具不提供 RPC 时不影响普通源码调试。
        try
        {
            await tclReady.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
        }
        catch (TimeoutException ex)
        {
            throw new StudioXException("OPENOCD_PLOT_UNAVAILABLE", "本次 OpenOCD 未确认 Tcl 采样端口，请查看调试日志；普通源码调试仍可使用。", ex);
        }
        if (memoryClient is null)
        {
            var connection = new OpenOcdMemoryClient();
            try
            {
                await connection.ConnectAsync(tclPort, token);
                memoryClient = connection;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
        return await memoryClient.ReadAsync(address, count, token);
    }
    private readonly TaskCompletionSource detached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ToolProtocolProcess? openocd, gdb;
    private long logCharacters;
    private int disposed, faulted;
    private bool closing;
    private volatile bool targetRunning, targetConnected;
    public event Action<string>? RecordReceived;
    public GdbDebugAdapter Adapter
    {
        get;
    }
    private GdbProcessTransport(string logPath, DebugTargetProfile target)
    {
        Adapter = new(this, target);
        try
        {
            job = new();
            log = new(logPath, false, new UTF8Encoding(false))
            {
                AutoFlush = true
            };
        }
        catch
        {
            job?.Dispose();
            throw;
        }
    }

    /// <summary>仅加载本地符号，不取得探针租约、不启动 OpenOCD，也不连接目标。</summary>
    public static async Task<GdbProcessTransport> StartLocalAsync(HardwareDebugPreparation preparation, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var plan = OpenOcdDebugPlanner.Create(preparation.ProjectDirectory, preparation.Configuration, preparation.Tools, preparation.Elf,
            connectUnderReset: preparation.ConnectUnderReset, useStLinkHla: preparation.UseStLinkHla);
        var transport = new GdbProcessTransport(preparation.LogPath, OpenOcdDebugPlanner.ResolveTarget(preparation.Configuration))
        {
            verificationTimeout = TimeSpan.FromMinutes(preparation.VerificationMinutes)
        };
        try
        {
            // CubeMX 预设及用户链接选项可能剥离符号。让实际 GDB 在目标暂停之前判断，并复用同一进程。
            preparation.Progress?.Report(new("symbols", "启动 GDB，检查本次 ELF 的源码调试信息。"));
            // 与下载共用快照校验。私有目录由整个会话持有，保证后续 OpenOCD 读取同一份 ELF。
            transport.imageWorkspace = await OpenOcdService.StageImageAsync(preparation.Configuration,
                Path.GetFullPath(preparation.Elf), preparation.ElfSha256, token);
            transport.gdb = transport.Launch(plan.Gdb, plan.GdbArguments, preparation);
            transport.readers.Add(transport.DrainAsync(transport.gdb.StandardOutput, "GDB", 0));
            transport.readers.Add(transport.DrainAsync(transport.gdb.StandardError, "GDB stderr", 0));
            transport.readers.Add(transport.ObserveExitAsync(transport.gdb, "GDB"));
            foreach (var command in plan.SymbolCommands)
            {
                await transport.Adapter.SendAsync(command, token);
            }
            var sources = await transport.Adapter.SendAsync("-file-list-exec-source-files", token);
            if (sources.Get("files")?.Values.Any() != true)
            {
                throw new StudioXException("DEBUG_SYMBOLS", "ELF 不含源码调试信息，未连接探针。请选用 Debug 配置或启用 -g2/-g3，检查链接时是否剥离符号，重新编译并下载后调试。");
            }
            preparation.Progress?.Report(new("symbols", "GDB 已加载本次 ELF 并读到源码信息。", true));
            return transport;
        }
        catch
        {
            await transport.DisposeAsync();
            throw;
        }
    }

    public static async Task<(GdbProcessTransport Transport, OpenOcdDebugPlan Plan)> StartAsync(HardwareDebugPreparation preparation, CancellationToken token)
    {
        var transport = await StartLocalAsync(preparation, token);
        try
        {
            token.ThrowIfCancellationRequested();
            preparation.Progress?.Report(new("probe", "取得探针所有权并启动 OpenOCD；不会复用其他会话。"));
            transport.lease = ProbeLease.Acquire();
            // 只连接本次进程实际声明成功监听的端口，绝不复用已运行的未知 GDB server。
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            using var tclListener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            tclListener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var tclPort = ((IPEndPoint)tclListener.LocalEndpoint).Port;
            var plan = OpenOcdDebugPlanner.Create(preparation.ProjectDirectory, preparation.Configuration, preparation.Tools,
                preparation.Elf, port, tclPort, preparation.ConnectUnderReset, preparation.UseStLinkHla);
            transport.tclPort = tclPort;
            transport.waitingForReset = preparation.ConnectUnderReset;
            listener.Stop();
            tclListener.Stop();
            token.ThrowIfCancellationRequested();
            if (Stm32SwdPolicy.Applies(preparation.Configuration))
            {
                transport.swdStartup = new StringBuilder();
                var driver = preparation.Configuration.Options.ProbeId == "cmsis-dap" ? "CMSIS-DAP" :
                    preparation.UseStLinkHla ? "ST-Link HLA" : "ST-Link DAPDirect";
                var speed = OpenOcdDebugPlanner.DebugSpeedKhz(preparation.Configuration);
                transport.WriteLog($"{driver} / SWD {speed} kHz / connectUnderReset={preparation.ConnectUnderReset}");
            }
            if (preparation.Configuration.VendorDriver is { } vendorDriver)
            {
                transport.toolLeases.Add(vendorDriver.Acquire());
            }
            transport.boardLease = await OpenOcdService.VerifyBoardAsync(preparation.Configuration, preparation.Tools, transport.imageWorkspace, token);
            if (preparation.BuildGuard is { } guard)

            {
                transport.imageLease = await guard.AcquireAsync(preparation.ProjectDirectory, preparation.Elf, transport.imageWorkspace, token);
            }
            transport.openocd = transport.Launch(plan.OpenOcd, plan.OpenOcdArguments, preparation, openOcd: true);
            transport.progress = preparation.Progress;
            transport.readers.Add(transport.DrainAsync(transport.openocd.StandardOutput, "OpenOCD", port));
            transport.readers.Add(transport.DrainAsync(transport.openocd.StandardError, "OpenOCD", port));
            transport.readers.Add(transport.ObserveExitAsync(transport.openocd, "OpenOCD"));
            await transport.ready.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            if (preparation.ConnectUnderReset)
            {
                await transport.resetReady.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            }
            preparation.Progress?.Report(new("probe", "本会话 OpenOCD 已监听独立端口。", true));
            return (transport, plan);
        }
        catch (Exception error)
        {
            // 退出通知可能先于最后几行 stderr 到达。回收并读完两条管道后再归因，避免只看到 exit=1。
            await transport.DisposeAsync();
            if (!token.IsCancellationRequested && transport.swdStartup is { Length: > 0 } output &&
                OpenOcdDebugDiagnostics.Stm32SwdFailure(preparation.Configuration, output.ToString(), preparation.UseStLinkHla,
                    preparation.ConnectUnderReset, error) is { } diagnostic)
            {
                if (diagnostic.Code is "DEBUG_STLINK_ID" or "DEBUG_STLINK_SWD" or "DEBUG_DAP_ID" or "DEBUG_DAP_SWD")
                {
                    var probe = OpenOcdDebugPlanner.ResolveProbe(preparation.Configuration);
                    preparation.Progress?.Report(new("probe", $"已访问 {probe.DisplayName}，目标连接未完成。", true));
                    preparation.Progress?.Report(new("target", diagnostic.Message.Split('\n', 2)[0]));
                }
                throw diagnostic;
            }
            throw;
        }
    }
    private ToolProtocolProcess Launch(string executable, string[] arguments, HardwareDebugPreparation preparation, bool openOcd = false)
    {
        var toolLease = ToolUsageLease.ForExecutable(executable);
        if (toolLease is not null)
        {
            toolLeases.Add(toolLease);
        }
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = imageWorkspace?.DirectoryPath ??
                (openOcd ? preparation.Configuration.OpenOcdWorkingDirectory(preparation.ProjectDirectory) : preparation.ProjectDirectory),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        var process = ToolProtocolProcess.Launch(start, ToolsetEnvironment.Create(preparation.Tools), "DEBUG_PROCESS", job);
        WriteLog($"START {process.Id}: {executable}");
        return process;
    }
    private async Task DrainAsync(StreamReader stream, string channel, int port)
    {
        try
        {
            while (await stream.ReadLineAsync() is { } line)
            {
                if (line.Length > 1024 * 1024)
                {
                    throw new IOException("调试器输出记录过长。");
                }
                WriteLog(channel + " < " + line);
                if (channel == "OpenOCD" && swdStartup is not null && (!ready.Task.IsCompletedSuccessfully ||
                    waitingForReset && !resetReady.Task.IsCompletedSuccessfully))
                {
                    lock (logSync)
                    {
                        // 只保留启动末尾，完整输出仍按原样保存在会话日志。
                        const int limit = 8192;
                        swdStartup.AppendLine(line.Length <= limit ? line : line[^limit..]);
                        if (swdStartup.Length > limit)
                        {
                            swdStartup.Remove(0, swdStartup.Length - limit);
                        }
                    }
                }
                if (channel == "OpenOCD")
                {
                    if (line.Contains("STLINK", StringComparison.Ordinal) || line.Contains("CMSIS-DAP:", StringComparison.Ordinal))

                    {
                        progress?.Report(new("probe", line));
                    }
                    else if (line.Contains("Examination succeed", StringComparison.Ordinal) || line.Contains("processor detected", StringComparison.Ordinal))

                    {
                        progress?.Report(new("target", line));
                    }
                }
                if (channel == "OpenOCD" && line.Trim() == "STUDIOX_RESET_HALTED")
                {
                    resetReady.TrySetResult();
                }
                if (channel == "OpenOCD" && OpenOcdDebugDiagnostics.TargetExaminationFailure(line) is { } examinationFailure)
                {
                    progress?.Report(new("target", line));
                    // 有些 OpenOCD 在目标检查失败后仍监听 GDB；不能把端口当作连接成功。
                    Fail(examinationFailure);
                }
                if (channel == "OpenOCD" && line.Contains($"Listening on port {port} for gdb connections", StringComparison.Ordinal))
                {
                    ready.TrySetResult();
                }
                if (channel == "OpenOCD" && line.Contains($"Listening on port {tclPort} for tcl connections", StringComparison.Ordinal))
                {
                    tclReady.TrySetResult();
                }
                if (channel == "OpenOCD" && line.Contains("STUDIOX_DETACHED_RUNNING", StringComparison.Ordinal))
                {
                    detached.TrySetResult();
                }
                if (channel != "GDB")
                {
                    RecordReceived?.Invoke("&" + MiRecord.Quote(channel + ": " + line));
                    continue;
                }
                if (line.Length == 0 || line.Trim() == "(gdb)")
                {
                    continue;
                }
                var record = MiRecord.Parse(line);
                if (record.Kind == '*')
                {
                    if (record.Class == "running")
                    {
                        targetRunning = true;
                    }
                    else if (record.Class == "stopped")
                    {
                        targetRunning = false;
                    }
                }
                if (record.Kind == '^' && record.Token is { } id && pending.TryRemove(id, out var completion))
                {
                    completion.TrySetResult(line);
                }
                else
                {
                    RecordReceived?.Invoke(line);
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }
    private async Task ObserveExitAsync(ToolProtocolProcess process, string name)
    {
        await process.WaitForExitAsync();
        if (!closing)
        {
            Fail(new StudioXException("DEBUG_PROCESS_EXIT", $"{name} 意外退出，退出代码：{process.ExitCode}。请查看调试日志。"));
        }
    }
    private void Fail(Exception exception)
    {
        if (closing || Interlocked.Exchange(ref faulted, 1) != 0)
        {
            return;
        }
        WriteLog(exception.ToString());
        ready.TrySetException(exception);
        if (waitingForReset)
        {
            resetReady.TrySetException(exception);
        }
        foreach (var (id, item) in pending)
        {
            if (pending.TryRemove(id, out _))
            {
                item.TrySetException(exception);
            }
        }
        RecordReceived?.Invoke("=studiox-transport-error,msg=" + MiRecord.Quote(exception.Message));
    }
    public async Task<string> ExecuteAsync(string command, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        if (faulted != 0 || gdb is null || gdb.HasExited)
        {
            throw new StudioXException("DEBUG_DISCONNECTED", "调试器已断开，请结束会话后重新连接。");
        }
        var separator = command.IndexOf('-');
        if (separator <= 0 || !int.TryParse(command.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || command.Contains('\n') || command.Contains('\r'))
        {
            throw new ArgumentException("Invalid MI command.");
        }
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(id, completion))
        {
            throw new InvalidOperationException("Duplicate MI token.");
        }
        // 低速 SWD 的大映像校验允许更长时间；排队、管道发送和应答共用同一个截止时间。
        var timeout = command.Contains("monitor verify_image ", StringComparison.Ordinal) ? verificationTimeout : TimeSpan.FromSeconds(20);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            await writes.WaitAsync(deadline.Token);
            try
            {
                WriteLog("GDB > " + command);
                await gdb.StandardInput.WriteLineAsync(command.AsMemory(), deadline.Token);
                await gdb.StandardInput.FlushAsync(deadline.Token);
            }
            finally
            {
                writes.Release();
            }
            var result = await completion.Task.WaitAsync(deadline.Token);
            if (command.Contains("-target-select ", StringComparison.Ordinal) && MiRecord.Parse(result).Class == "connected")
            {
                targetConnected = true;
            }
            return result;
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            var failure = new TimeoutException("GDB 命令在排队、发送或等待应答时超时。", ex);
            Fail(failure);
            throw failure;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            Fail(ex);
            throw;
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }
    private void WriteLog(string text)
    {
        lock (logSync)
        {
            if (logCharacters > 20 * 1024 * 1024)
            {
                return;
            }
            log.WriteLine($"[{DateTimeOffset.Now:O}] {text}");
            logCharacters += text.Length;
            if (logCharacters > 20 * 1024 * 1024)
            {
                log.WriteLine("[会话日志达到 20 MiB，后续记录省略]");
            }
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed == 0 && targetConnected)
        {
            progress?.Report(new("restore", "结束本会话并检查目标恢复；不追加复位或下载。"));
        }
        if (memoryClient is not null)
        {
            await memoryClient.DisposeAsync();
            memoryClient = null;
        }
        Exception? detachFailure = null;
        var restoreConfirmed = false;
        // 先停止命令、移除断点并 detach；结束调试后目标恢复运行。
        if (disposed == 0 && faulted == 0 && targetConnected)
        {
            closing = true;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                if (targetRunning)
                {
                    CheckResponse(await ExecuteAsync("2000000000-exec-interrupt --all", timeout.Token));
                    while (targetRunning)
                    {
                        await Task.Delay(20, timeout.Token);
                    }
                }
                CheckResponse(await ExecuteAsync("2000000001-break-delete", timeout.Token));
                CheckResponse(await ExecuteAsync("2000000002-target-detach", timeout.Token));
                // extended-remote detach 保留 TCP；退出 GDB 后 OpenOCD 才触发 gdb-detach。
                CheckResponse(await ExecuteAsync("2000000003-gdb-exit", timeout.Token));
                await detached.Task.WaitAsync(timeout.Token);
                restoreConfirmed = true;
                progress?.Report(new("restored", "OpenOCD 已确认目标恢复运行。"));
                targetConnected = false;
            }
            catch (Exception ex)
            {
                detachFailure = ex;
                WriteLog("结束会话未能确认目标恢复运行：" + ex.Message);
            }
        }
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }
        closing = true;
        foreach (var (_, item) in pending)
        {
            item.TrySetException(new StudioXException("DEBUG_DISCONNECTED", "调试会话已关闭。"));
        }
        // 正常断开由应用层发送 detach；异常时只回收本会话拥有的进程，不附加复位/烧录动作。
        try
        {
            foreach (var process in new[] { gdb, openocd })
            {
                if (process is not null)
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(true);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    catch (System.ComponentModel.Win32Exception ex)
                    {
                        WriteLog("进程回收失败，交由作业对象清理：" + ex.Message);
                    }
                }
            }
        }
        finally
        {
            job.Dispose();
            try
            {
                await Task.WhenAll(readers);
            }
            finally
            {
                gdb?.Dispose();
                openocd?.Dispose();
                boardLease?.Dispose();
                imageLease?.Dispose();
                imageWorkspace?.Dispose();
                try
                {
                    lock (logSync)
                    {
                        log.Dispose();
                    }
                }
                finally
                {
                    foreach (var toolLease in toolLeases)
                    {
                        toolLease.Dispose();
                    }
                    lease?.Dispose();
                }
            }
        }
        if (detachFailure is not null)
        {
            progress?.Report(new("restore-failed", "探针已释放，但未确认目标恢复运行：" + detachFailure.Message));
            throw new StudioXException("DEBUG_DETACH", "调试进程和探针已释放，但未确认芯片恢复运行。请查看会话日志后重新连接。", detachFailure);
        }
        if (!restoreConfirmed && (targetConnected || waitingForReset))
        {
            progress?.Report(new("restore-failed", "会话进程和探针已释放；没有取得目标恢复运行的确认，请查看原始日志。"));
        }
    }
    private static void CheckResponse(string text)
    {
        var record = MiRecord.Parse(text);
        if (record.Class == "error")
        {
            throw new StudioXException("GDB_COMMAND", record.Data.String("msg"));
        }
    }
}
