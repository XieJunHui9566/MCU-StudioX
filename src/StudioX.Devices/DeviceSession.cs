namespace StudioX.Devices;

using System.Diagnostics;

/// <summary>唯一连接所有者；日志、绘图和记录器只能通过订阅观察同一数据流。</summary>
public sealed class DeviceSession : IAsyncDisposable
{
    private readonly IDeviceTransport transport;
    private readonly Action<DeviceSession> released;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly object sync = new();
    private readonly List<FrameSubscription> subscriptions = [];
    private Task pump = Task.CompletedTask;
    private bool started;
    private Task? shutdown;
    private bool completed;
    private Exception? failure;
    internal DeviceSession(string key, IDeviceTransport transport, Action<DeviceSession> released)
    {
        Key = key;
        this.transport = transport;
        this.released = released;
    }
    public string Key
    {
        get;
    }
    public bool IsSimulated => transport.IsSimulated;
    public Exception? Failure
    {
        get
        {
            lock (sync)
            {
                return failure;
            }
        }
    }
    public FrameSubscription Subscribe(int capacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(shutdown is not null, this);
            var subscription = new FrameSubscription(capacity, Remove);
            if (completed)
            {
                subscription.Complete(failure);
            }
            else
            {
                subscriptions.Add(subscription);
            }
            // 首个观察者就绪后才读取，避免串口启动时的首包落在订阅建立之前。
            if (!started)
            {
                started = true;
                pump = Task.Run(PumpAsync);
            }
            return subscription;
        }
    }
    private void Remove(FrameSubscription subscription)
    {
        lock (sync)
        {
            subscriptions.Remove(subscription);
        }
    }
    public async ValueTask SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        CancellationToken sessionToken;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(shutdown is not null, this);
            sessionToken = lifetime.Token;
        }
        using var linked = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionToken)
            : null;
        var token = linked?.Token ?? sessionToken;
        await sendGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref shutdown) is not null, this);
            await transport.SendAsync(bytes, token).ConfigureAwait(false);
        }
        finally
        {
            sendGate.Release();
        }
    }
    private async Task PumpAsync()
    {
        long sequence = 0;
        Exception? error = null;
        try
        {
            await foreach (var bytes in transport.ReceiveAsync(lifetime.Token))
            {
                var frame = new DeviceFrame(sequence++, Stopwatch.GetTimestamp(), transport.IsSimulated, bytes);
                lock (sync)
                {
                    foreach (var subscriber in subscriptions)
                    {
                        subscriber.Publish(frame);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            lock (sync)
            {
                completed = true;
                failure = error;
                foreach (var subscriber in subscriptions)
                {
                    subscriber.Complete(error);
                }
            }
        }
    }
    public ValueTask DisposeAsync()
    {
        lock (sync)
        {
            // 首次订阅与关闭共用同一把锁；并发关闭者等待相同的清理结果。
            return new(shutdown ??= Task.Run(ShutdownAsync));
        }
    }

    private async Task ShutdownAsync()
    {
        var stopped = Task.WhenAll(lifetime.CancelAsync(), pump);
        try
        {
            await stopped.ConfigureAwait(false);
        }
        finally
        {
            await sendGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup) when (stopped.Exception is { } failure)
            {
                throw new AggregateException("设备收发停止和传输清理均失败。", failure, cleanup);
            }
            finally
            {
                sendGate.Release();
                released(this);
                lifetime.Dispose();
            }
        }
    }
}
