namespace StudioX.PluginRuntimeValidation;

using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using StudioX.Extensions;

internal static class ProtocolFrameChecks
{
    private static readonly TimeSpan TimeoutPerRequest = TimeSpan.FromSeconds(5);
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });

    internal static async Task<string> RunAsync(Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await CheckPipeAsync(check, deadline.Token);
        await CheckSplitUtf8Async(check, deadline.Token);
        return "Protocol frames: open-pipe 1024/2048/4096/16384-byte responses, adjacent responses and split UTF-8 passed";
    }

    private static async Task CheckPipeAsync(Action<bool, string> check, CancellationToken token)
    {
        var name = "StudioX-frames-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 16384, 4096);
        await using var peer = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(token), peer.ConnectAsync(token));
        using var requests = new StreamReader(peer, Encoding.UTF8, leaveOpen: true);
        await using var output = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true);
        await using var connection = new PluginProtocolConnection(server, output,
            (_, _, _) => throw new InvalidOperationException("Unexpected request."),
            (_, _, _) => throw new InvalidOperationException("Unexpected event."));

        async Task<(Task<JsonElement> Pending, byte[] Frame, string Expected)> PrepareAsync(int byteCount, char marker)
        {
            var pending = connection.RequestAsync("invoke", Empty, TimeoutPerRequest, token);
            using var request = JsonDocument.Parse(await requests.ReadLineAsync(token) ?? throw new EndOfStreamException());
            var id = request.RootElement.GetProperty("requestId").GetString();
            byte[] Frame(string payload) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                protocolVersion = 2,
                kind = "response",
                requestId = id,
                payload
            }) + "\r\n");
            var expected = new string(marker, byteCount - Frame("").Length);
            var frame = Frame(expected);
            check(frame.Length == byteCount, $"exact {byteCount}-byte frame including CRLF");
            return (pending, frame, expected);
        }

        // 对端保持打开，且在收到响应前不写下一帧。读满缓冲区也必须立即交付已有的完整行。
        foreach (var size in new[] { 1024, 2048, 4096, 16384 })
        {
            var item = await PrepareAsync(size, 'x');
            await peer.WriteAsync(item.Frame, token);
            check((await item.Pending).GetString() == item.Expected, $"full {size}-byte response without EOF or another write");
        }

        // 一次写入两帧，故意倒序返回，检查余下的行和请求关联都没有丢失。
        var first = await PrepareAsync(303, 'a');
        var second = await PrepareAsync(721, 'b');
        byte[] adjacent = [.. second.Frame, .. first.Frame];
        await peer.WriteAsync(adjacent, token);
        var results = await Task.WhenAll(first.Pending, second.Pending);
        check(results[0].GetString() == first.Expected && results[1].GetString() == second.Expected,
            "adjacent responses routed by request ID");
    }

    private static async Task CheckSplitUtf8Async(Action<bool, string> check, CancellationToken token)
    {
        const string expected = "编译完成𠮷";
        var received = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new SingleByteStream(Encoding.UTF8.GetBytes(
            "\uFEFF{\"protocolVersion\":2,\"kind\":\"event\",\"method\":\"log\",\"payload\":\"" + expected + "\"}\r\n"));
        await using var connection = new PluginProtocolConnection(stream, TextWriter.Null,
            (_, _, _) => throw new InvalidOperationException("Unexpected request."),
            (_, payload, _) =>
            {
                received.TrySetResult(payload.GetString());
                return Task.CompletedTask;
            });
        check(await received.Task.WaitAsync(TimeoutPerRequest, token) == expected, "BOM, UTF-8 and CRLF split across individual reads");
    }

    // 明确控制读边界，避免管道合并多次写入后掩盖多字节字符被拆分的情况。
    private sealed class SingleByteStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty)
            {
                return 0;
            }
            if (Position == Length)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return Read(buffer.Span[..1]);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
