namespace StudioX.Application.CodeIntelligence;

using System.Globalization;
using System.Text;

/// <summary>单个 LSP 输出通道的字节分帧器。正文只按字节数读取，预读到的下一帧留在本实例。</summary>
internal sealed class LanguageServerMessageReader(Stream stream)
{
    private const int MaximumHeaderSize = 8192;
    private const int MaximumBodySize = 16 * 1024 * 1024;
    private readonly byte[] buffer = new byte[MaximumHeaderSize];
    private int start;
    private int end;

    public async ValueTask<int> ReadHeaderAsync(CancellationToken token)
    {
        var scanned = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var offset = buffer.AsSpan(start + scanned, end - start - scanned).IndexOf("\r\n\r\n"u8);
            if (offset >= 0)
            {
                var size = scanned + offset;
                var length = ParseLength(buffer.AsSpan(start, size));
                start += size + 4;
                return length;
            }
            if (end - start == MaximumHeaderSize)
            {
                throw new IOException("LSP 消息头超出限制。");
            }
            // 只有末尾三个字节可能与下一块组成分隔符，分片较小时无需重扫整个头。
            scanned = Math.Max(0, end - start - 3);
            if (start != 0)
            {
                buffer.AsSpan(start, end - start).CopyTo(buffer);
                end -= start;
                start = 0;
            }
            var count = await stream.ReadAsync(buffer.AsMemory(end), token).ConfigureAwait(false);
            if (count == 0)
            {
                throw new EndOfStreamException("clangd 输出已结束。");
            }
            end += count;
        }
    }

    public ValueTask ReadBodyAsync(Memory<byte> body, CancellationToken token)
    {
        var available = Math.Min(body.Length, end - start);
        buffer.AsMemory(start, available).CopyTo(body);
        start += available;
        return available == body.Length ? ValueTask.CompletedTask : stream.ReadExactlyAsync(body[available..], token);
    }

    private static int ParseLength(ReadOnlySpan<byte> header)
    {
        var length = -1;
        ReadOnlySpan<byte> key = "Content-Length:"u8;
        foreach (var range in header.Split("\r\n"u8))
        {
            var line = header[range];
            if (line.Length < key.Length || !Ascii.EqualsIgnoreCase(line[..key.Length], key))
            {
                continue;
            }
            if (length >= 0 || !int.TryParse(line[key.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out length) ||
                length is < 0 or > MaximumBodySize)
            {
                throw new IOException("LSP 消息体长度无效、重复或超出限制。");
            }
        }
        return length >= 0 ? length : throw new IOException("LSP 消息头缺少 Content-Length。");
    }
}
