namespace StudioX.Extensions;

using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using StudioX.Extensions.Abstractions;
using StudioX.Foundation;

/// <summary>JSON 行协议的双向关联与取消；读取循环独立于工具处理，避免嵌套回调死锁。</summary>
public sealed class PluginProtocolConnection : IAsyncDisposable
{
    private readonly TextReader input;
    private readonly TextWriter output;
    private readonly Func<string, JsonElement, CancellationToken, Task<JsonElement>> onRequest;
    private readonly Func<string, JsonElement, CancellationToken, Task> onEvent;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim writerGate = new(1, 1);
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> incoming = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> handlers = new(StringComparer.Ordinal);
    private readonly object eventGate = new();
    private Task eventTail = Task.CompletedTask;
    private int eventCount;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private readonly Task reader;
    private Exception? terminationError;
    private int disposed;

    /// <summary>直接从尚未读取的 UTF-8 管道接收消息，输入流由调用方持有。</summary>
    public PluginProtocolConnection(
        Stream input,
        TextWriter output,
        Func<string, JsonElement, CancellationToken, Task<JsonElement>> onRequest,
        Func<string, JsonElement, CancellationToken, Task> onEvent)
        : this(new PluginPipeReader(input), output, onRequest, onEvent)
    {
    }

    /// <summary>构建后立即读取；所有输出由同一信号量串行写入。</summary>
    public PluginProtocolConnection(
        TextReader input,
        TextWriter output,
        Func<string, JsonElement, CancellationToken, Task<JsonElement>> onRequest,
        Func<string, JsonElement, CancellationToken, Task> onEvent)
    {
        this.input = input;
        this.output = output;
        this.onRequest = onRequest;
        this.onEvent = onEvent;
        reader = Task.Run(ReadAsync);
    }

    /// <summary>协议关闭时完成；异常保留进程或协议的原始诊断。</summary>
    public Task Completion => reader;

    /// <summary>单次调用拥有独立超时；取消通知对端，并移除响应等待者。</summary>
    public async Task<JsonElement> RequestAsync(string method, JsonElement payload, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        deadline.CancelAfter(timeout);
        var id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 先校验计时参数。容量判断和登记必须是同一个操作，且不能在持锁时等待管道。
        lock (pending)
        {
            if (pending.Count >= 32)
            {
                throw new StudioXException("PLUGIN_BUSY", "插件在途请求超过限制。");
            }
            pending.Add(id, completion);
        }
        var sent = false;
        try
        {
            await SendAsync(new PluginProtocolMessage(2, "request", id, method, payload), deadline.Token).ConfigureAwait(false);
            sent = true;
            return await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (sent && !lifetime.IsCancellationRequested)
            {
                try
                {
                    using var cancelDeadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    cancelDeadline.CancelAfter(TimeSpan.FromSeconds(1));
                    await SendAsync(new PluginProtocolMessage(2, "cancel", id), cancelDeadline.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    // 对端可能已经退出；调用者的取消语义优先，关闭诊断由 Completion 保留。
                }
            }
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            if (lifetime.IsCancellationRequested)
            {
                if (terminationError is { } protocolError)
                {
                    ExceptionDispatchInfo.Capture(protocolError).Throw();
                }
                throw new StudioXException("PLUGIN_EXIT", "插件协议连接已结束。");
            }
            throw new StudioXException("PLUGIN_TIMEOUT", $"插件调用超时：{method}");
        }
        finally
        {
            lock (pending)
            {
                pending.Remove(id);
            }
        }
    }

    /// <summary>发布 panel 或 log 等无需响应的数据事件。</summary>
    public async Task PublishAsync(string kind, JsonElement payload, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        await SendAsync(new PluginProtocolMessage(2, "event", Method: kind, Payload: payload), linked.Token).ConfigureAwait(false);
    }

    /// <summary>等待已读取的回调快照，保证激活响应之前的面板事件已经交付应用。</summary>
    public Task DrainHandlersAsync(CancellationToken cancellationToken)
    {
        Task[] snapshot;
        lock (eventGate)
        {
            // 捕获已读事件的队尾；后来的事件不延长这次 Drain，也不能越过之前的回调。
            snapshot = handlers.Values.Append(eventTail).ToArray();
        }
        return Task.WhenAll(snapshot).WaitAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }
        await lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await reader.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 调用等待者已经取得关闭异常；清理不重复抛出同一个协议错误。
        }
        var running = handlers.Values.ToArray();
        try
        {
            await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 回调原始失败已由 Completion/Drain 暴露；忽略取消的插件最终由所有者终止进程树。
        }
        // 回调可能忽略取消，信号量与 lifetime 由仍在清理的异步操作使用，不提前释放。
    }

    private async Task SendAsync(PluginProtocolMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var line = JsonSerializer.Serialize(message, Options);
        if (line.Length > PluginLineReader.MaximumMessageLength)
        {
            throw new StudioXException("PLUGIN_PROTOCOL_LIMIT", "插件协议消息超过 1 MiB 字符限制。");
        }
        await writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await output.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (!lifetime.IsCancellationRequested)
            {
                // 已开始写入后无法判定对端收到了多少字符。不能把下一条消息拼到残帧上。
                var failure = error is OperationCanceledException
                    ? new StudioXException("PLUGIN_TIMEOUT", "插件协议写入中断，连接已关闭。", error)
                    : error;
                Interlocked.CompareExchange(ref terminationError, failure, null);
                await lifetime.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            writerGate.Release();
        }
    }

    private async Task ReadAsync()
    {
        Exception? failure = null;
        try
        {
            var lines = PluginLineReader.ForExtension(input);
            while (!lifetime.IsCancellationRequested)
            {
                var line = await lines.ReadAsync(lifetime.Token).ConfigureAwait(false)
                    ?? throw new StudioXException("PLUGIN_EXIT", "插件标准输出已关闭。");
                lifetime.Token.ThrowIfCancellationRequested();
                Dispatch(line.Span);
            }
            // ReadAsync 可以在取消竞态中返回已经读到的数据；此时循环直接退出，仍须传播回调原错。
            if (terminationError is { } callbackError)
            {
                failure = callbackError;
                ExceptionDispatchInfo.Capture(callbackError).Throw();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // 生命周期关闭属于正常清理，仍需取消全部在途双向调用。
            if (terminationError is { } callbackError)
            {
                failure = callbackError;
                ExceptionDispatchInfo.Capture(callbackError).Throw();
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            var error = failure ?? terminationError ?? new StudioXException("PLUGIN_EXIT", "插件协议连接已结束。");
            Interlocked.CompareExchange(ref terminationError, error, null);
            FailPending(error);
            await lifetime.CancelAsync().ConfigureAwait(false);
        }
    }

    private void FailPending(Exception error)
    {
        lock (pending)
        {
            // 所有等待者都使用异步 continuation，不在这里执行外部回调。
            foreach (var completion in pending.Values)
            {
                completion.TrySetException(error);
            }
        }
    }

    private void Dispatch(ReadOnlySpan<char> line)
    {
        var message = JsonSerializer.Deserialize<PluginProtocolMessage>(line, Options);
        if (message is null || message.ProtocolVersion != 2 || string.IsNullOrWhiteSpace(message.Kind))
        {
            throw new StudioXException("PLUGIN_PROTOCOL", "插件协议版本或消息无效。");
        }
        if (message.Kind == "response" && !string.IsNullOrWhiteSpace(message.RequestId))
        {
            TaskCompletionSource<JsonElement>? completion;
            lock (pending)
            {
                pending.TryGetValue(message.RequestId, out completion);
            }
            if (completion is not null)
            {
                if (message.ErrorCode is not null)
                {
                    completion.TrySetException(new StudioXException(message.ErrorCode, message.Error ?? "插件调用失败。"));
                }
                else if (message.Payload is { } payload)
                {
                    completion.TrySetResult(payload);
                }
                else
                {
                    completion.TrySetException(new StudioXException("PLUGIN_PROTOCOL", "插件响应缺少结果。"));
                }
            }
            // 对端在取消通知前完成的迟到响应不再交付给其他请求。
            return;
        }
        if (message.Kind == "cancel" && !string.IsNullOrWhiteSpace(message.RequestId))
        {
            if (incoming.TryGetValue(message.RequestId, out var cancellation))
            {
                try
                {
                    cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // 处理器可能在查找请求后刚好发完响应并释放了令牌。
                }
            }
            return;
        }
        if (message.Kind == "request" && !string.IsNullOrWhiteSpace(message.RequestId) && !string.IsNullOrWhiteSpace(message.Method))
        {
            if (incoming.Count >= 32)
            {
                throw new StudioXException("PLUGIN_BUSY", "插件入站请求超过限制。");
            }
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            cancellation.CancelAfter(TimeSpan.FromMinutes(15));
            if (!incoming.TryAdd(message.RequestId, cancellation))
            {
                cancellation.Dispose();
                throw new StudioXException("PLUGIN_PROTOCOL", "插件复用了在途请求 ID。");
            }
            // 回调生命周期不使用对端提供的 ID，避免响应完成前复用 ID 覆盖旧任务。
            Track(Guid.NewGuid().ToString("N"), () => HandleRequestAsync(message, cancellation));
            return;
        }
        if (message.Kind == "event" && !string.IsNullOrWhiteSpace(message.Method) && message.Payload is { } eventPayload)
        {
            lock (eventGate)
            {
                if (eventCount >= 64)
                {
                    throw new StudioXException("PLUGIN_BUSY", "插件事件队列超过限制。");
                }
                var previous = eventTail;
                eventCount++;
                // 读取循环只入队，不等待回调；回调中的双向 hostCall 仍能收到协议响应。
                eventTail = Track(Guid.NewGuid().ToString("N"), async () =>
                {
                    try
                    {
                        // 显式前驱保证线序，不依赖线程池或信号量唤醒顺序。
                        await previous.ConfigureAwait(false);
                        lifetime.Token.ThrowIfCancellationRequested();
                        await onEvent(message.Method, eventPayload, lifetime.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException exception) when (!lifetime.IsCancellationRequested)
                    {
                        // 非会话取消不能留下已取消的前驱链，否则后续事件会被静默跳过。
                        throw new StudioXException("PLUGIN_EVENT_CANCELLED", "插件事件回调意外取消，协议会话已结束。", exception);
                    }
                    finally
                    {
                        lock (eventGate)
                        {
                            eventCount--;
                        }
                    }
                });
            }
            return;
        }
        throw new StudioXException("PLUGIN_PROTOCOL", "插件消息种类或必填字段无效。");
    }

    private Task Track(string id, Func<Task> action)
    {
        var task = Task.Run(action);
        handlers[id] = task;
        _ = task.ContinueWith(completed =>
        {
            handlers.TryRemove(id, out _);
            if (completed.IsFaulted)
            {
                Interlocked.CompareExchange(ref terminationError, completed.Exception!.GetBaseException(), null);
                FailPending(completed.Exception!.GetBaseException());
                lifetime.Cancel();
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private async Task HandleRequestAsync(PluginProtocolMessage message, CancellationTokenSource cancellation)
    {
        try
        {
            PluginProtocolMessage response;
            try
            {
                var result = await onRequest(message.Method!, message.Payload ?? JsonSerializer.SerializeToElement(new
                {
                }), cancellation.Token)
                    .ConfigureAwait(false);
                response = new PluginProtocolMessage(2, "response", message.RequestId, Payload: result);
            }
            catch (Exception exception)
            {
                var code = exception is StudioXException studio ? studio.Code : exception is PluginHostException host ? host.Code : exception is OperationCanceledException ? "PLUGIN_CANCELLED" : "PLUGIN_EXCEPTION";
                response = new PluginProtocolMessage(2, "response", message.RequestId, ErrorCode: code, Error: exception.ToString());
            }
            // 对端不读取响应时仍占用入站额度，防止已处理请求无限堆积在写入信号量后面。
            await SendAsync(response, lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            incoming.TryRemove(message.RequestId!, out _);
            cancellation.Dispose();
        }
    }
}
