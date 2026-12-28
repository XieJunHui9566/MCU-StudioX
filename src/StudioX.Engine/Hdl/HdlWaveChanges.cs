namespace StudioX.Engine.Hdl;

using System.Collections;
using System.Numerics;
using StudioX.Foundation;

/// <summary>按信号分块的只读事件表。别名共享同一表，按索引读取时才还原 VCD 字符串。</summary>
public sealed class HdlWaveChanges : IReadOnlyList<HdlWaveChange>
{
    internal sealed class Budget
    {
        private long remaining = 384L * 1024 * 1024;
        internal void Reserve(int bytes)
        {
            remaining -= bytes;
            if (remaining < 0)
            {
                throw VcdReader.WaveLimit("波形索引超过 384 MiB");
            }
        }
    }

    private const string Alphabet = "01xz";
    private readonly List<(long[] Times, byte[] Values)> blocks = [];
    private readonly Budget budget;
    private readonly int shift;
    private readonly int mask;
    private readonly int stride;
    private readonly int prefix;
    internal int Width
    {
        get;
    }
    public int Count
    {
        get; private set;
    }
    public int Length => Count;
    public HdlWaveChange this[int index] => new(TickAt(index), ValueAt(index));

    internal HdlWaveChanges(int width, Budget budget)
    {
        Width = width;
        this.budget = budget;
        // 保留原始位串长度，与总线声明位宽分开。短串的高位依据 VCD 规则扩展。
        prefix = width == 1 ? 0 : width <= 255 ? 1 : 2;
        stride = prefix + (width + 3) / 4;
        shift = Math.Min(12, BitOperations.Log2(65536u / (uint)stride));
        mask = (1 << shift) - 1;
    }

    internal long TickAt(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
        return blocks[index >> shift].Times[index & mask];
    }

    private ReadOnlySpan<byte> Read(int index) =>
        blocks[index >> shift].Values.AsSpan((index & mask) * stride, stride);

    private int Size(ReadOnlySpan<byte> data) => prefix switch
    {
        0 => 1,
        1 => data[0],
        _ => data[0] | data[1] << 8
    };

    private static char Digit(ReadOnlySpan<byte> data, int offset) =>
        Alphabet[(data[offset >> 2] >> (2 * (offset & 3))) & 3];

    internal char BitAt(int index, int offset)
    {
        var data = Read(index);
        var length = Size(data);
        var bits = data[prefix..];
        if (offset < length)
        {
            return Digit(bits, offset);
        }
        var first = Digit(bits, length - 1);
        return first is 'x' or 'z' ? first : '0';
    }

    internal string ValueAt(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
        if (Width == 1)
        {
            return Read(index)[0] switch
            {
                0 => "0",
                1 => "1",
                2 => "x",
                _ => "z"
            };
        }
        return string.Create(Size(Read(index)), (this, index), static (text, state) =>
        {
            var (events, i) = state;
            var bits = events.Read(i)[events.prefix..];
            for (var j = 0; j < text.Length; j++)
            {
                text[^(j + 1)] = Digit(bits, j);
            }
        });
    }

    internal void Append(long tick, ReadOnlySpan<char> value)
    {
        if (value.Length == 0 || value.Length > Width)

        {
            throw new StudioXException("HDL_VCD", "VCD 数值为空或超出信号位宽。");
        }
        Span<byte> data = stackalloc byte[stride];
        data.Clear();
        if (prefix > 0)
        {
            data[0] = (byte)value.Length;
        }
        if (prefix == 2)
        {
            data[1] = (byte)(value.Length >> 8);
        }
        for (var i = 0; i < value.Length; i++)
        {
            var code = value[^(i + 1)] switch
            {
                '0' => 0,
                '1' => 1,
                'x' or 'X' => 2,
                'z' or 'Z' => 3,
                _ => throw new StudioXException("HDL_VCD", "VCD 数字信号数值无效。")
            };
            data[prefix + (i >> 2)] |= (byte)(code << (2 * (i & 3)));
        }

        // 同一 tick 只保留最终状态；若它又变回上一状态，不制造虚假边沿。
        if (Count > 0 && TickAt(Count - 1) == tick)
        {
            Count--;
        }
        if (Count > 0 && data.SequenceEqual(Read(Count - 1)))
        {
            return;
        }
        var block = Count >> shift;
        var slot = Count & mask;
        if (block == blocks.Count)
        {
            var capacity = block == 0 ? 8 : mask + 1;
            budget.Reserve(capacity * (8 + stride));
            blocks.Add((new long[capacity], new byte[capacity * stride]));
        }
        var (times, values) = blocks[block];
        if (slot == times.Length)
        {
            budget.Reserve(slot * (8 + stride));
            Array.Resize(ref times, slot * 2);
            Array.Resize(ref values, slot * 2 * stride);
            blocks[block] = (times, values);
        }
        times[slot] = tick;
        data.CopyTo(values.AsSpan(slot * stride));
        Count++;
    }

    public IEnumerator<HdlWaveChange> GetEnumerator()
    {
        for (var i = 0; i < Count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
