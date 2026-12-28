namespace StudioX.Devices;

using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using StudioX.Foundation;

public static class CaptureFile
{
    public static async Task WriteAsync(string path, DeviceSession session, FrameSubscription subscription, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 16384, FileOptions.Asynchronous);
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        var newline = Encoding.UTF8.GetBytes(Environment.NewLine);
        JsonSerializer.Serialize(writer, new CaptureHeader(1, "host-monotonic", Stopwatch.Frequency, session.Key, session.IsSimulated));
        writer.Flush();
        buffer.Write(newline);
        await stream.WriteAsync(buffer.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        try
        {
            await foreach (var frame in subscription.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // 直接写 UTF-8 和 Base64，不生成整行字符串。取消只在帧之间生效，避免留下半行。
                cancellationToken.ThrowIfCancellationRequested();
                buffer.ResetWrittenCount();
                writer.Reset(buffer);
                writer.WriteStartObject();
                writer.WriteNumber(nameof(CapturedFrame.Sequence), frame.Sequence);
                writer.WriteNumber(nameof(CapturedFrame.Timestamp), frame.Timestamp);
                writer.WriteBase64String(nameof(CapturedFrame.Base64), frame.Payload.Span);
                writer.WriteEndObject();
                writer.Flush();
                buffer.Write(newline);
                await stream.WriteAsync(buffer.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    public static async IAsyncEnumerable<CapturedFrame> ReadAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384);
        var lines = new BufferedLineReader(reader, Array.MaxLength - 1, requireTerminator: false, acceptCarriageReturn: true);
        var first = await lines.ReadAsync(cancellationToken).ConfigureAwait(false);
        var header = first is { } value ? JsonSerializer.Deserialize<CaptureHeader>(value.Span) : null;
        if (header is null || header.FormatVersion != 1 || header.ClockDomain != "host-monotonic" || header.TicksPerSecond <= 0)
        {
            throw new StudioXException("CAPTURE_FORMAT", "记录文件格式不支持。");
        }
        long previous = -1;
        long previousTime = -1;
        while (await lines.ReadAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            var frame = JsonSerializer.Deserialize<CapturedFrame>(line.Span) ?? throw new StudioXException("CAPTURE_FRAME", "记录帧为空。");
            if (frame.Sequence <= previous || frame.Timestamp < previousTime)
            {
                throw new StudioXException("CAPTURE_ORDER", "记录帧顺序无效。");
            }
            if (frame.Base64 is null || !Base64.IsValid(frame.Base64))
            {
                throw new StudioXException("CAPTURE_FRAME", "记录帧的 Base64 数据无效。");
            }
            previous = frame.Sequence;
            previousTime = frame.Timestamp;
            yield return frame;
        }
    }
}
