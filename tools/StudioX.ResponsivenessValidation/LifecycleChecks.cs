using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using StudioX.Application.Serial;
using StudioX.Devices;
using StudioX.Foundation;

internal static class LifecycleChecks
{
    public static async Task<string> OwnershipAsync()
    {
        var timeout = TimeSpan.FromSeconds(3);
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new FakeTransport { OpenGate = opening.Task, CloseGate = closing.Task };
        await using var hub = new DeviceHub();
        var connecting = hub.OpenAsync(slow);
        var other = hub.ReserveAsync("fixture:other");
        var independent = other.IsCompletedSuccessfully;
        var duplicate = hub.ReserveAsync(slow.Key.ToUpperInvariant());
        opening.SetResult();
        using var unrelated = await other.WaitAsync(timeout);
        var session = await connecting.WaitAsync(timeout);
        try
        {
            using var unexpected = await duplicate.WaitAsync(timeout);
            throw new InvalidOperationException("连接建立期间不得重复预约。");
        }
        catch (StudioXException ex) when (ex.Code == "DEVICE_OWNED")
        {
        }
        var first = session.DisposeAsync().AsTask();
        var second = session.DisposeAsync().AsTask();
        var shutdown = hub.DisposeAsync().AsTask();
        var premature = second.IsCompleted || shutdown.IsCompleted;
        closing.SetResult();
        await Task.WhenAll(first, second, shutdown).WaitAsync(timeout);
        if (!independent || premature || slow.Closes != 1)
        {
            throw new InvalidOperationException($"independent={independent}, premature={premature}, closes={slow.Closes}");
        }

        var stopping = new DeviceHub();
        var never = new FakeTransport { OpenGate = Task.Delay(Timeout.Infinite) };
        var pending = stopping.OpenAsync(never);
        await stopping.DisposeAsync().AsTask().WaitAsync(timeout);
        try
        {
            await pending.WaitAsync(timeout);
            throw new InvalidOperationException("退出时发布了迟到的设备会话。");
        }
        catch (OperationCanceledException) when (never.Closed)
        {
        }
        return "unrelated reservation, exclusive open, shared shutdown and cancellation of pending open";
    }

    public static async Task<string> SerialAsync(string output)
    {
        await using var hub = new DeviceHub();
        var fake = new FakeTransport();
        await using (var service = new SerialTerminalService(hub, output, _ => fake))
        {
            await service.ConnectAsync(new("COM99")).WaitAsync(TimeSpan.FromSeconds(2));
            var bytes = Encoding.UTF8.GetBytes("\x1b[32mdiagnostic\x1b[0m\r\n");
            for (var i = 0; i < 1000; i++)
            {
                fake.Packets.Writer.TryWrite(bytes);
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (service.Status.Received != bytes.Length * 1000)
            {
                await Task.Delay(5, deadline.Token);
            }
            _ = service.ReadDisplay(-1, false);
            await service.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(2));
            if (service.Status.Connected || !fake.Closed)
            {
                throw new InvalidOperationException("模拟串口没有释放。");
            }
        }
        var blocked = new FakeTransport { BlockSend = true };
        var session = await hub.OpenAsync(blocked);
        var sending = session.SendAsync(new byte[] { 1 }).AsTask();
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            await sending;
            throw new InvalidOperationException("已关闭会话仍完成了阻塞发送。");
        }
        catch (OperationCanceledException)
        {
        }
        if (!blocked.Closed)
        {
            throw new InvalidOperationException("发送取消后没有释放模拟传输。");
        }
        return "1000 ANSI frames, disconnect, blocked TX cancellation, ownership released";
    }

    public static async Task<string> TerminalAsync()
    {
        await using var terminal = new PseudoConsoleProcess();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        terminal.Output += text =>
        {
            if (text.Contains("ready", StringComparison.Ordinal))
            {
                ready.TrySetResult();
            }
        };
        await Task.Run(() => terminal.Start(Environment.ProcessPath!, "--child idle", Environment.CurrentDirectory,
            new Dictionary<string, string> { ["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows) }, 120, 20));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var paste = terminal.WriteAsync(new string('x', 1024 * 1024));
        await Task.Delay(50);
        await Task.WhenAll(terminal.DisposeAsync().AsTask(), terminal.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await paste.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (IOException)
        { /* 关闭正在写入的管道应显式报告中断。 */
        }
        await terminal.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        return "1 MiB paste and concurrent ConPTY shutdown completed";
    }

    private sealed class FakeTransport : IDeviceTransport
    {
        public Channel<ReadOnlyMemory<byte>> Packets { get; } = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        public string Key => "responsiveness:fake-serial";
        public bool IsSimulated => true;
        public bool BlockSend
        {
            get; init;
        }
        public Task OpenGate { get; init; } = Task.CompletedTask;
        public Task CloseGate { get; init; } = Task.CompletedTask;
        public int Closes
        {
            get; private set;
        }
        public bool Closed => Closes != 0;

        public ValueTask OpenAsync(CancellationToken cancellationToken) => new(OpenGate.WaitAsync(cancellationToken));
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var packet in Packets.Reader.ReadAllAsync(cancellationToken))
            {
                yield return packet;
            }
        }
        public async ValueTask SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            if (BlockSend)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }
        public async ValueTask DisposeAsync()
        {
            await CloseGate;
            Closes++;
            Packets.Writer.TryComplete();
        }
    }
}
