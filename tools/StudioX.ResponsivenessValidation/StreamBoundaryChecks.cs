using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudioX.Application.Editing;
using StudioX.Devices;
using StudioX.Extensions;
using StudioX.Extensions.Abstractions;
using StudioX.Foundation;
using static StreamChecks;

internal static class StreamBoundaryChecks
{
    internal static async Task RunAsync(string output)
    {
        await CheckLinesAsync();
        await CheckEventsAsync();
        await CheckHistoryAsync(Path.Combine(output, "history-boundaries"));
        await CheckCaptureAsync(Path.Combine(output, "mixed.jsonl"));
        await CheckQueuedFramesAsync(Path.Combine(output, "queued.sxcapture"));
        Console.WriteLine("PASS stream boundaries, cancellation, ordering and history integrity");
    }

    private static async Task CheckLinesAsync()
    {
        using var source = new SingleCharacterReader("ab\r\nc\r\n\rend");
        var lines = new BufferedLineReader(source, 3, requireTerminator: false, acceptCarriageReturn: true);
        foreach (var expected in new[] { "ab", "c", "", "end" })
        {
            Require((await lines.ReadAsync())?.ToString() == expected);
        }
        Require(await lines.ReadAsync() is null);
        var exact = new string('x', SerialScriptContract.MaxLine);
        var script = PluginLineReader.ForScript(new StringReader(exact + "\nne\rxt\r\ntail"));
        Require((await script.ReadAsync())?.ToString() == exact);
        await RejectAsync<OperationCanceledException>(() => script.ReadAsync(new CancellationToken(true)).AsTask());
        Require((await script.ReadAsync())?.ToString() == "next");
        await RejectAsync<EndOfStreamException>(() => script.ReadAsync().AsTask());
        var oversized = PluginLineReader.ForScript(new StringReader(new string('\r', exact.Length + 1) + "\n"));
        await RejectAsync<InvalidDataException>(() => oversized.ReadAsync().AsTask());
        var decoder = PluginLineReader.ForDecoder(new StringReader("first\nlast"));
        Require((await decoder.ReadAsync())?.ToString() == "first");
        Require((await decoder.ReadAsync())?.ToString() == "last");
        Require(await decoder.ReadAsync() is null);
    }

    private static async Task CheckEventsAsync()
    {
        const string events = "\uFEFFdata: {\"choices\":[\r\ndata: {\"delta\":{\"content\":\"中文😀\"}}]}\r\n\r\ndata: [DONE]";
        using var content = new StreamContent(new SingleByteStream(Encoding.UTF8.GetBytes(events)));
        Require((await ReadEvents(content, _ =>
        {
        }, default)).Content == "中文😀");
        using var invalid = new ByteArrayContent([(byte)':', 0xff, (byte)'\n']);
        await RejectAsync<StudioXException>(() => ReadEvents(invalid, _ =>
        {
        }, default), "AI_RESPONSE_FORMAT");
        using var truncated = new ByteArrayContent(": comment\n\n"u8.ToArray());
        await RejectAsync<StudioXException>(() => ReadEvents(truncated, _ =>
        {
        }, default), "AI_RESPONSE_FORMAT");
        using var oversized = new ByteArrayContent(new byte[1024 * 1024 + 1]);
        await RejectAsync<StudioXException>(() => ReadEvents(oversized, _ =>
        {
        }, default), "AI_RESPONSE_SIZE");
    }

    private static async Task CheckHistoryAsync(string root)
    {
        const string path = "中文.c";
        var history = new LocalHistoryService(root);
        var text = new string('x', 65535) + "😀中文";
        await history.CaptureAsync(root, path, text, "initial");
        await history.CaptureAsync(root, path, text, "repeat");
        var entry = (await history.ListAsync(root, path)).Single();
        Require(entry.Hash == Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
        var file = Directory.GetFiles(root, "*.json", SearchOption.AllDirectories).Single();
        var modified = File.GetLastWriteTimeUtc(file);
        var length = new FileInfo(file).Length;
        await JsonStore.WriteAsync(file, entry with
        {
            Text = "y" + text[1..]
        });
        File.SetLastWriteTimeUtc(file, modified);
        Require(new FileInfo(file).Length == length);
        await history.CaptureAsync(root, path, text, "after tampering");
        Require(Directory.GetFiles(root, "*.json", SearchOption.AllDirectories).Length == 2);
        await RejectAsync<StudioXException>(() => history.ListAsync(root, path), "HISTORY_HASH");
    }

    private static async Task CheckCaptureAsync(string path)
    {
        var header = JsonSerializer.Serialize(new CaptureHeader(1, "host-monotonic", 1000, "fixture", true));
        var first = JsonSerializer.Serialize(new CapturedFrame(1, 2, "/w=="));
        async Task ReadPairAsync(CapturedFrame last)
        {
            await File.WriteAllTextAsync(path, header + "\r\n" + first + "\r" + JsonSerializer.Serialize(last));
            var frames = new List<CapturedFrame>();
            await foreach (var frame in CaptureFile.ReadAsync(path))
            {
                frames.Add(frame);
            }
            Require(frames is [{ Sequence: 1 }, var second] && second == last);
        }

        await ReadPairAsync(new(3, 2, "AA=="));
        await RejectAsync<StudioXException>(() => ReadPairAsync(new(1, 3, "AA==")), "CAPTURE_ORDER");
        await RejectAsync<StudioXException>(() => ReadPairAsync(new(2, 1, "AA==")), "CAPTURE_ORDER");
        await RejectAsync<StudioXException>(() => ReadPairAsync(new(2, 3, "?")), "CAPTURE_FRAME");
    }

    private static async Task CheckQueuedFramesAsync(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var hub = new DeviceHub();
        await using var session = await hub.OpenAsync(new SimulationTransport(TimeSpan.FromMilliseconds(10)), timeout.Token);
        using var recording = session.Subscribe();
        using var observer = session.Subscribe();
        var expected = new List<DeviceFrame>();
        for (var i = 0; i < 4; i++)
        {
            expected.Add(await observer.Reader.ReadAsync(timeout.Token));
        }
        // 模拟磁盘写入滞后。停止接收时所有帧仍在队列中，必须能连同最后一帧一起写回。
        recording.Dispose();
        await CaptureFile.WriteAsync(path, session, recording, timeout.Token);
        Require(recording.DroppedFrames == 0 && recording.Reader.Completion.IsCompletedSuccessfully);
        var actual = new List<CapturedFrame>();
        await foreach (var frame in CaptureFile.ReadAsync(path, timeout.Token))
        {
            actual.Add(frame);
        }
        foreach (var frame in expected)
        {
            Require(actual[(int)frame.Sequence] == new CapturedFrame(frame.Sequence, frame.Timestamp, Convert.ToBase64String(frame.Payload.Span)));
        }
    }

    private static async Task RejectAsync<T>(Func<Task> action, string? code = null) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T error) when (code is null || error is StudioXException studio && studio.Code == code)
        {
            return;
        }
        throw new InvalidOperationException($"应拒绝输入并报告 {code ?? typeof(T).Name}。");
    }

    private sealed class SingleCharacterReader(string text) : StringReader(text)
    {
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..1], token);
    }

    private sealed class SingleByteStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..1], token);
    }
}
