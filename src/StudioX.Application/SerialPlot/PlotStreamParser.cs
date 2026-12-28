namespace StudioX.Application.SerialPlot;

using System.Buffers;
using System.Globalization;
using System.Text;

/// <summary>跨 USB 包增量组帧；数据丢失时等到下一个组结束符再同步，禁止拼出伪数值。</summary>
public sealed class PlotStreamParser
{
    public const int MaximumChannels = 16;
    public const int MaximumRecordLength = 4096;
    private readonly string field;
    private readonly string terminator;
    private readonly Decoder decoder = new UTF8Encoding(false, true).GetDecoder();
    private readonly char[] pending;
    private int pendingLength;
    private bool discarding;
    private bool firstCharacter = true;
    public int Channels
    {
        get; private set;
    }
    public PlotStreamParser(PlotFormat format)
    {
        (field, terminator) = format.Validate();
        pending = new char[MaximumRecordLength + terminator.Length + 1];
    }

    public void LoseSynchronization()
    {
        decoder.Reset();
        pendingLength = 0;
        discarding = true;
    }

    public void Feed(ReadOnlySpan<byte> bytes, Action<double[]?, string?> record)
    {
        var chars = ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetMaxCharCount(bytes.Length));
        try
        {
            int length;
            try
            {
                // 整块解码成功后再发布，损坏的 UTF-8 不能留下部分记录。
                length = decoder.GetChars(bytes, chars, false);
            }
            catch (DecoderFallbackException)
            {
                LoseSynchronization();
                record(null, "收到非 UTF-8 文本，已丢弃该数据块并重新同步。");
                return;
            }
            Consume(chars.AsSpan(0, length), record);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars, clearArray: true);
        }
    }

    private void Consume(ReadOnlySpan<char> chars, Action<double[]?, string?> record)
    {
        foreach (var c in chars)
        {
            if (firstCharacter)
            {
                firstCharacter = false;
                if (c == '\uFEFF')
                {
                    continue;
                }
            }
            pending[pendingLength++] = c;
            var bodyLength = pendingLength - terminator.Length;
            if (c == terminator[^1] && bodyLength >= 0 && pending.AsSpan(bodyLength, terminator.Length).SequenceEqual(terminator))
            {
                var publish = !discarding;
                pendingLength = 0;
                discarding = false;
                if (publish)
                {
                    Parse(pending.AsSpan(0, bodyLength), record);
                }
            }
            else if (bodyLength > MaximumRecordLength)
            {
                var report = !discarding;
                discarding = true;
                // 只在缓冲填满时保留可能跨块的结束符前缀，避免丢弃期间逐字符搬移。
                pending.AsSpan(bodyLength, terminator.Length).CopyTo(pending);
                pendingLength = terminator.Length;
                if (report)
                {
                    record(null, $"单组超过 {MaximumRecordLength} 个字符，丢弃到下一个组结束符。");
                }
            }
        }
    }

    private void Parse(ReadOnlySpan<char> line, Action<double[]?, string?> record)
    {
        if (line.Length > MaximumRecordLength)
        {
            record(null, "数据组过长。");
            return;
        }
        Span<double> values = stackalloc double[MaximumChannels];
        var count = 0;
        var invalid = 0;
        foreach (var part in line.Split(field.AsSpan()))
        {
            var i = count++;
            if (i < MaximumChannels && invalid == 0 &&
                (!double.TryParse(line[part].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) ||
                 !double.IsFinite(values[i]) || Math.Abs(values[i]) > 1e100))
            {
                invalid = i + 1;
            }
        }
        if (count > MaximumChannels || (Channels != 0 && count != Channels))
        {
            record(null, $"通道数不匹配：收到 {count}，期望 {(Channels == 0 ? "1–16" : Channels.ToString(CultureInfo.InvariantCulture))}。");
            return;
        }
        if (invalid != 0)
        {
            record(null, $"第 {invalid} 通道不是有效数值（支持小数、负数、科学计数，绝对值 ≤ 1e100）。");
            return;
        }
        Channels = count;
        record(values[..count].ToArray(), null);
    }
}
