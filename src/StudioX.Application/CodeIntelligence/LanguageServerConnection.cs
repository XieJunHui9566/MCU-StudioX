namespace StudioX.Application.CodeIntelligence;

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using StudioX.Foundation;

/// <summary>独立子进程上的 LSP 消息通道；UTF-8 字节分帧与 UTF-16 文本坐标分开处理。</summary>
internal sealed class LanguageServerConnection : IAsyncDisposable
{
    private readonly ToolProtocolProcess process;
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pending = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task reader;
    private readonly Task errors;
    private int nextId;
    private int disposed;
    private readonly Action<string, JsonElement>? notification;
    private readonly Action<string> log;
    private Exception? failure;
    private int readerCompleted;
    public Exception? Failure => Volatile.Read(ref failure);
    public bool IsRunning
    {
        get
        {
            try
            {
                return !process.HasExited && Volatile.Read(ref readerCompleted) == 0;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    public LanguageServerConnection(string executable, string workingDirectory, string cacheDirectory, Action<string> log,
        Action<string, JsonElement>? notification = null)
    {
        this.notification = notification;
        this.log = log;
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "--background-index", "-j=2", "--clang-tidy=false", "--header-insertion=never", "--completion-style=detailed",
            "--completion-parse=always", "--use-dirty-headers", "--limit-results=100", "--log=error", "--enable-config=false", "--pch-storage=memory", "--compile-commands-dir=" + cacheDirectory })
        {
            start.ArgumentList.Add(argument);
        }
        var indexDirectory = Directory.CreateDirectory(PathBoundary.Resolve(cacheDirectory, ".cache")).FullName;
        process = ToolProtocolProcess.Launch(start, errorCode: "LANGUAGE_START", writeDirectories: [indexDirectory]);
        reader = ReadAsync();
        errors = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardError.ReadLineAsync(lifetime.Token).ConfigureAwait(false) is { } line)
                {
                    log(line);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (IOException ex)
            {
                log(ex.Message);
            }
        });
    }

    public Task NotifyAsync(string method, object? parameters, CancellationToken token = default) => SendAsync(new { jsonrpc = "2.0", method, @params = parameters }, token);
    public async Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken token)
    {
        var id = Interlocked.Increment(ref nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = completion;
        try
        {
            if (!IsRunning)
            {
                throw new StudioXException("LANGUAGE_EXITED", "代码提示服务已退出，等待自动恢复。", Failure);
            }
            await SendAsync(new
            {
                jsonrpc = "2.0",
                id,
                method,
                @params = parameters
            }, token).ConfigureAwait(false);
            try
            {
                return await completion.Task.WaitAsync(TimeSpan.FromSeconds(12), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await TryCancelAsync(id).ConfigureAwait(false);
                throw;
            }
            catch (TimeoutException)
            {
                await TryCancelAsync(id).ConfigureAwait(false);
                throw new StudioXException("LANGUAGE_TIMEOUT", "代码提示服务响应超时，可再次按 Ctrl+Space 重试。");
            }
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }
    private async Task TryCancelAsync(int id)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(200));
        try
        {
            await NotifyAsync("$/cancelRequest", new
            {
                id
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or StudioXException)
        {
            log("代码提示请求取消通知未送达：" + ex.Message);
        }
    }
    private async Task SendAsync(object value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var body = JsonSerializer.SerializeToUtf8Bytes(value);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var acquired = false;
        var started = false;
        try
        {
            // 排队时立即撤回。已经发出帧头后，下一次按键应让本帧短暂收尾，不能直接杀死正在读草稿的 clangd。
            using (var queued = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token))
            {
                await writer.WaitAsync(queued.Token).ConfigureAwait(false);
                acquired = true;
                queued.Token.ThrowIfCancellationRequested();
            }
            using var frame = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            using var cancellation = token.UnsafeRegister(static state =>
                ((CancellationTokenSource)state!).CancelAfter(TimeSpan.FromMilliseconds(250)), frame);
            token.ThrowIfCancellationRequested();
            started = true;
            await process.StandardInput.BaseStream.WriteAsync(header, frame.Token).ConfigureAwait(false);
            await process.StandardInput.BaseStream.WriteAsync(body, frame.Token).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(frame.Token).ConfigureAwait(false);
            // 成功发送的 didOpen / didChange 必须让调用方登记版本，取消在下一条消息或等待响应时生效。
        }
        catch (OperationCanceledException ex)
        {
            if (started && !process.HasExited)
            {
                // 中途取消也可能留下半帧，终止自有服务后由上层恢复，不能继续拼接消息。
                process.Kill(entireProcessTree: true);
            }
            token.ThrowIfCancellationRequested();
            lifetime.Token.ThrowIfCancellationRequested();
            throw new StudioXException("LANGUAGE_IO_TIMEOUT", "代码提示服务通信超时；重新打开工程可重启。", ex);
        }
        finally
        {
            if (acquired)
            {
                writer.Release();
            }
        }
    }
    private async Task ReadAsync()
    {
        Exception terminalFailure = new StudioXException("LANGUAGE_EXITED", "代码提示服务已关闭。");
        try
        {
            var input = new LanguageServerMessageReader(process.StandardOutput.BaseStream);
            while (!lifetime.IsCancellationRequested)
            {
                var length = await input.ReadHeaderAsync(lifetime.Token).ConfigureAwait(false);
                var buffer = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    var body = buffer.AsMemory(0, length);
                    await input.ReadBodyAsync(body, lifetime.Token).ConfigureAwait(false);
                    using var json = JsonDocument.Parse(body);
                    await DispatchAsync(json.RootElement).ConfigureAwait(false);
                }
                finally
                {
                    // JsonDocument 借用正文内存，完成派发和结果复制之后才能归还。
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                }
            }
        }
        catch (Exception ex)
        {
            terminalFailure = ex;
        }
        finally
        {
            Volatile.Write(ref failure, terminalFailure);
            Volatile.Write(ref readerCompleted, 1);
            if (!lifetime.IsCancellationRequested)
            {
                log("clangd 消息通道已结束：" + terminalFailure);
            }
            foreach (var entry in pending)
            {
                if (pending.TryRemove(entry.Key, out var completion))
                {
                    completion.TrySetException(terminalFailure);
                }
            }
        }
    }

    private async ValueTask DispatchAsync(JsonElement message)
    {
        if (message.TryGetProperty("id", out var id))
        {
            if (message.TryGetProperty("method", out _))
            {
                await SendAsync(new
                {
                    jsonrpc = "2.0",
                    id = id.Clone(),
                    error = new
                    {
                        code = -32601,
                        message = "Unsupported client method"
                    }
                }, lifetime.Token).ConfigureAwait(false);
            }
            else if (id.TryGetInt32(out var number) && pending.TryGetValue(number, out var completion))
            {
                // 等待者由 RequestAsync 的 finally 移除。解析失败时仍可通过通道终止路径交付原始错误。
                if (message.TryGetProperty("error", out var error))
                {
                    completion.TrySetException(new StudioXException("LANGUAGE_REQUEST", error.ToString()));
                }
                else if (message.TryGetProperty("result", out var result))
                {
                    completion.TrySetResult(result.Clone());
                }
                else
                {
                    completion.TrySetException(new StudioXException("LANGUAGE_REQUEST", "clangd 响应缺少 result 或 error。"));
                }
            }
        }
        else if (message.TryGetProperty("method", out var method) && message.TryGetProperty("params", out var parameters))
        {
            notification?.Invoke(method.GetString() ?? "", parameters);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }
        try
        {
            if (!process.HasExited && Volatile.Read(ref readerCompleted) == 0)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await RequestAsync("shutdown", null, timeout.Token).ConfigureAwait(false);
                    await NotifyAsync("exit", null, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or StudioXException)
                {
                }
            }
            lifetime.Cancel();
            if (!process.HasExited)
            {
                try
                {
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().ConfigureAwait(false);
                }
            }
            await Task.WhenAll(reader, errors).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                // 服务已提前退出时上面的等待可能同步完成。目录复核和撤权仍须离开 UI 线程，并在重开前完成。
                await Task.Run(process.Dispose).ConfigureAwait(false);
            }
            finally
            {
                lifetime.Dispose();
                writer.Dispose();
            }
        }
    }
}
