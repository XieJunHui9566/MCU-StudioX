namespace StudioX.Devices;

using StudioX.Foundation;

public sealed class DeviceHub : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, TaskCompletionSource> opening = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DeviceSession> sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> reservations = new(StringComparer.OrdinalIgnoreCase);
    private readonly object sync = new();
    private Task? shutdown;

    public async Task<DeviceSession> OpenAsync(IDeviceTransport transport, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = transport.Key;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(shutdown is not null, this);
            // 同一连接从打开开始到失败清理结束始终独占，慢驱动不会阻塞其他端口。
            if (sessions.ContainsKey(key) || reservations.Contains(key) || !opening.TryAdd(key, finished))
            {
                throw new StudioXException("DEVICE_OWNED", $"连接 {key} 已由一个会话占用。");
            }
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            await transport.OpenAsync(linked.Token).ConfigureAwait(false);
            lock (sync)
            {
                linked.Token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(shutdown is not null, this);
                var session = new DeviceSession(key, transport, Release);
                sessions.Add(key, session);
                return session;
            }
        }
        catch (Exception failure)
        {
            try
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                throw new AggregateException("连接失败，且设备清理未完成。", failure, cleanup);
            }
            throw;
        }
        finally
        {
            lock (sync)
            {
                opening.Remove(key);
                finished.SetResult();
            }
        }
    }

    /// <summary>阻止串口采集与外部下载进程同时取得同一连接；调用方必须在工具退出后释放。</summary>
    public Task<DeviceConnectionReservation> ReserveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<DeviceConnectionReservation>(cancellationToken);
        }
        lock (sync)
        {
            if (shutdown is not null)
            {
                return Task.FromException<DeviceConnectionReservation>(new ObjectDisposedException(nameof(DeviceHub)));
            }
            if (opening.ContainsKey(key) || sessions.ContainsKey(key) || !reservations.Add(key))
            {
                return Task.FromException<DeviceConnectionReservation>(
                    new StudioXException("DEVICE_OWNED", $"连接 {key} 已占用；请先停止该端口的串口采集或下载。"));
            }
        }
        return Task.FromResult(new DeviceConnectionReservation(() =>
        {
            lock (sync)
            {
                reservations.Remove(key);
            }
        }));
    }

    private void Release(DeviceSession session)
    {
        lock (sync)
        {
            if (sessions.TryGetValue(session.Key, out var existing) && ReferenceEquals(existing, session))
            {
                sessions.Remove(session.Key);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (sync)
        {
            return new(shutdown ??= Task.Run(ShutdownAsync));
        }
    }

    private async Task ShutdownAsync()
    {
        Task[] pending;
        DeviceSession[] current;
        lock (sync)
        {
            pending = opening.Values.Select(item => item.Task).ToArray();
            current = sessions.Values.ToArray();
        }
        try
        {
            // 即使某个传输关闭失败，其余会话和仍在打开的句柄也必须全部完成清理。
            var cancel = lifetime.CancelAsync();
            var closing = current.Select(session => session.DisposeAsync().AsTask());
            await Task.WhenAll(pending.Concat(closing).Append(cancel)).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Dispose();
        }
    }
}
