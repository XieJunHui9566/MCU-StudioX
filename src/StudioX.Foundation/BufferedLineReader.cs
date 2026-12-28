namespace StudioX.Foundation;

/// <summary>单消费者分块行读取器。返回的内存只在下一次读取前有效，输入的生命周期由调用方管理。</summary>
public sealed class BufferedLineReader
{
    private readonly TextReader input;
    private readonly int maximum;
    private readonly bool requireTerminator;
    private readonly bool acceptCarriageReturn;
    private char[] buffer;
    private int start;
    private int end;
    private bool skipLf;

    public BufferedLineReader(TextReader input, int maximum, bool requireTerminator, bool acceptCarriageReturn = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximum);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(maximum, Array.MaxLength);
        this.input = input;
        this.maximum = maximum;
        this.requireTerminator = requireTerminator;
        this.acceptCarriageReturn = acceptCarriageReturn;
        buffer = new char[Math.Min(maximum + 1, 16384)];
    }

    public async ValueTask<ReadOnlyMemory<char>?> ReadAsync(CancellationToken token = default)
    {
        var scanned = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (skipLf && start < end)
            {
                skipLf = false;
                if (buffer[start] == '\n')
                {
                    start++;
                }
            }
            var next = start + scanned;
            var pending = buffer.AsSpan(next, end - next);
            var delimiter = acceptCarriageReturn ? pending.IndexOfAny('\r', '\n') : pending.IndexOf('\n');
            if (delimiter >= 0)
            {
                var line = buffer.AsMemory(start, scanned + delimiter);
                skipLf = buffer[next + delimiter] == '\r';
                start = next + delimiter + 1;
                return line;
            }
            scanned = end - start;
            if (scanned > maximum)
            {
                throw new InvalidDataException("输入行超过长度限制。");
            }
            if (start != 0)
            {
                buffer.AsSpan(start, scanned).CopyTo(buffer);
                start = 0;
                end = scanned;
            }
            if (end == buffer.Length)
            {
                // 恰好达到上限的行仍可接收一个结束符。先用长整数计算，避免扩容回绕。
                Array.Resize(ref buffer, (int)Math.Min(maximum + 1, buffer.Length * 2L));
            }
            var count = await input.ReadAsync(buffer.AsMemory(end), token).ConfigureAwait(false);
            if (count == 0)
            {
                if (end == 0)
                {
                    return null;
                }
                if (requireTerminator)
                {
                    throw new EndOfStreamException("输入在行结束前被截断。");
                }
                start = end;
                return buffer.AsMemory(0, end);
            }
            end += count;
        }
    }
}
