namespace StudioX.Engine.Hdl;

using System.Runtime.CompilerServices;

/// <summary>原始信号或其中一位的事件视图。单个位的时间和值均取自原始 VCD。</summary>
public readonly struct HdlWaveTrace
{
    private readonly HdlWaveChange[] changes;
    private readonly int bitOffset;
    private readonly BitEdges? edges;

    private HdlWaveTrace(HdlWaveChange[] changes, int bitOffset, BitEdges? edges)
    {
        this.changes = changes;
        this.bitOffset = bitOffset;
        this.edges = edges;
    }

    public int Count => edges?.Count ?? changes?.Length ?? 0;
    public long TickAt(int changeIndex) => changes[edges?.SourceAt(changeIndex) ?? changeIndex].Tick;

    /// <summary>返回该时刻前（含该时刻）的最后一次本位变化序号。首次赋值前为 -1。</summary>
    public int LastChangeAt(long tick)
    {
        var count = Count;
        if (count == 0 || tick < changes[0].Tick)
        {
            return -1;
        }
        if (count == 1 || tick >= changes[^1].Tick)
        {
            return count - 1;
        }
        // 在共享的原始时间轴上二分一次，再用块内偏移定位子行的真实边沿。
        var low = 0;
        var high = changes.Length;
        while (low + 1 < high)
        {
            var middle = low + (high - low) / 2;
            if (changes[middle].Tick <= tick)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }
        return edges?.LastAtSource(low) ?? low;
    }

    public string ValueAt(int changeIndex)
    {
        var value = changes[edges?.SourceAt(changeIndex) ?? changeIndex].Value;
        if (bitOffset < 0)
        {
            return value;
        }
        return ReadBit(value, bitOffset) switch
        {
            '0' => "0",
            '1' => "1",
            'z' => "z",
            _ => "x"
        };
    }

    internal static HdlWaveTrace Whole(HdlWaveChange[] changes) => new(changes, -1, null);

    internal static HdlWaveTrace Bit(HdlWaveChange[] changes, int bitOffset)
    {
        if (changes.Length <= 1)
        {
            return new(changes, bitOffset, null);
        }
        var cache = caches.GetValue(changes, static _ => new BitCache());
        return new(changes, bitOffset, cache.GetEdges(changes, bitOffset));
    }

    private static char ReadBit(string value, int offset)
    {
        var index = value.Length - 1 - offset;
        // VCD 省略的高位按首位 x/z 延伸，其余补零（如 b1 表示 0001）。
        return index >= 0 ? value[index] : value[0] is 'x' or 'z' ? value[0] : '0';
    }

    // 别名共用原事件数组和缓存。随波形释放，仅按需为最近浏览的位保留索引。
    private static readonly ConditionalWeakTable<HdlWaveChange[], BitCache> caches = new();

    private sealed class BitCache
    {
        private sealed record Entry(int BitOffset, BitEdges? Edges);
        private readonly Dictionary<int, LinkedListNode<Entry>> traces = [];
        private readonly LinkedList<Entry> recent = [];

        internal BitEdges? GetEdges(HdlWaveChange[] changes, int bitOffset)
        {
            lock (traces)
            {
                if (traces.TryGetValue(bitOffset, out var cached))
                {
                    if (cached != recent.First)
                    {
                        recent.Remove(cached);
                        recent.AddFirst(cached);
                    }
                    return cached.Value.Edges;
                }
                var entry = new Entry(bitOffset, BitEdges.Build(changes, bitOffset));
                if (traces.Count == 64)
                {
                    traces.Remove(recent.Last!.Value.BitOffset);
                    recent.RemoveLast();
                }
                traces.Add(bitOffset, recent.AddFirst(entry));
                return entry.Edges;
            }
        }
    }

    private sealed class BitEdges(byte[] offsets, int[] blockStarts)
    {
        internal int Count => offsets.Length;

        internal int SourceAt(int index)
        {
            var offset = offsets[index];
            var low = 0;
            var high = blockStarts.Length;
            while (low + 1 < high)
            {
                var middle = low + (high - low) / 2;
                if (blockStarts[middle] <= index)
                {
                    low = middle;
                }
                else
                {
                    high = middle;
                }
            }
            return (low << 8) + offset;
        }

        internal int LastAtSource(int sourceIndex)
        {
            var block = sourceIndex >> 8;
            if (block >= blockStarts.Length)
            {
                return Count - 1;
            }
            var offset = sourceIndex & 255;
            var low = blockStarts[block];
            var high = block + 1 < blockStarts.Length ? blockStarts[block + 1] : Count;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                if (offsets[middle] <= offset)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }
            return low - 1;
        }

        internal static BitEdges? Build(HdlWaveChange[] changes, int bitOffset)
        {
            // 每个真实位跳变只记一个块内偏移；每 256 个原始事件至多记录一个块首。
            // 即使是高频总线，也不为子行复制时间戳和数值对象。
            List<byte> offsets = [0];
            List<int> blockStarts = [0];
            var previous = ReadBit(changes[0].Value, bitOffset);
            for (var i = 1; i < changes.Length; i++)
            {
                var current = ReadBit(changes[i].Value, bitOffset);
                if (current == previous)
                {
                    continue;
                }
                previous = current;
                var block = i >> 8;
                while (blockStarts.Count <= block)
                {
                    blockStarts.Add(offsets.Count);
                }
                offsets.Add((byte)(i & 255));
            }
            // 每一项都是该位的变化时可以直接索引原数组。
            return offsets.Count == changes.Length ? null : new(offsets.ToArray(), blockStarts.ToArray());
        }
    }
}
