namespace StudioX.Engine.Hdl;

using System.Numerics;
using System.Runtime.CompilerServices;

/// <summary>原始信号或其中一位的事件视图。单个位的时间和值均取自原始 VCD。</summary>
public readonly struct HdlWaveTrace
{
    private readonly HdlWaveChanges changes;
    private readonly int bitOffset;
    private readonly BitEdges? edges;

    private HdlWaveTrace(HdlWaveChanges changes, int bitOffset, BitEdges? edges)
    {
        this.changes = changes;
        this.bitOffset = bitOffset;
        this.edges = edges;
    }

    public int Count => edges?.Count ?? changes?.Length ?? 0;
    public long TickAt(int changeIndex) => changes.TickAt(edges?.SourceAt(changeIndex) ?? changeIndex);

    /// <summary>返回该时刻前（含该时刻）的最后一次本位变化序号。首次赋值前为 -1。</summary>
    public int LastChangeAt(long tick)
    {
        var count = Count;
        if (count == 0 || tick < changes.TickAt(0))
        {
            return -1;
        }
        if (count == 1 || tick >= changes.TickAt(changes.Count - 1))
        {
            return count - 1;
        }
        // 在共享的原始时间轴上二分一次，再用块内偏移定位子行的真实边沿。
        var low = 0;
        var high = changes.Length;
        while (low + 1 < high)
        {
            var middle = low + (high - low) / 2;
            if (changes.TickAt(middle) <= tick)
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

    /// <summary>严格跳到当前位置之前或之后的边沿，初始赋值不算边沿。极性筛选仅匹配确定的 0 和 1。</summary>
    public long? FindEdge(long tick, bool forward, bool? rising = null)
    {
        var index = LastChangeAt(tick);
        if (forward)
        {
            index = Math.Max(1, index + 1);
        }
        else if (index >= 0 && TickAt(index) == tick)
        {
            index--;
        }
        for (; index > 0 && index < Count; index += forward ? 1 : -1)
        {
            if (rising is null || (ValueAt(index - 1), ValueAt(index)) == (rising.Value ? ("0", "1") : ("1", "0")))

            {
                return TickAt(index);
            }
        }
        return null;
    }

    public string ValueAt(int changeIndex)
    {
        var index = edges?.SourceAt(changeIndex) ?? changeIndex;
        if (bitOffset < 0)
        {
            return changes.ValueAt(index);
        }
        return changes.BitAt(index, bitOffset) switch
        {
            '0' => "0",
            '1' => "1",
            'z' => "z",
            _ => "x"
        };
    }

    internal static HdlWaveTrace Whole(HdlWaveChanges changes) => new(changes, -1, null);

    internal static HdlWaveTrace Bit(HdlWaveChanges changes, int bitOffset)
    {
        if (changes.Length <= 1)
        {
            return new(changes, bitOffset, null);
        }
        var cache = caches.GetValue(changes, static _ => new BitCache());
        return new(changes, bitOffset, cache.GetEdges(changes, bitOffset));
    }

    // 别名共用原事件数组和缓存。随波形释放，仅按需为最近浏览的位保留索引。
    private static readonly ConditionalWeakTable<HdlWaveChanges, BitCache> caches = new();

    private sealed class BitCache
    {
        private sealed record Entry(int BitOffset, BitEdges? Edges);
        private readonly Dictionary<int, LinkedListNode<Entry>> traces = [];
        private readonly LinkedList<Entry> recent = [];

        internal BitEdges? GetEdges(HdlWaveChanges changes, int bitOffset)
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
                if (traces.Count >= 32)
                {
                    traces.Remove(recent.Last!.Value.BitOffset);
                    recent.RemoveLast();
                }
                traces.Add(bitOffset, recent.AddFirst(entry));
                return entry.Edges;
            }
        }
    }

    // 每 64 个总线事件存一个变化位图和块首序号。仅索引可见过的位，密集跳变也不逐个保存偏移。
    private sealed class BitEdges(ulong[] masks, int[] starts, int count)
    {
        internal int Count => count;

        internal int SourceAt(int index)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
            var low = 0;
            var high = starts.Length;
            while (low + 1 < high)
            {
                var middle = low + (high - low) / 2;
                if (starts[middle] <= index)
                {
                    low = middle;
                }
                else
                {
                    high = middle;
                }
            }
            var mask = masks[low];
            for (var i = starts[low]; i < index; i++)
            {
                mask &= mask - 1;
            }
            return (low << 6) + BitOperations.TrailingZeroCount(mask);
        }

        internal int LastAtSource(int sourceIndex)
        {
            var block = sourceIndex >> 6;
            var mask = ulong.MaxValue >> (63 - (sourceIndex & 63));
            return starts[block] + BitOperations.PopCount(masks[block] & mask) - 1;
        }

        internal static BitEdges? Build(HdlWaveChanges changes, int bitOffset)
        {
            var masks = new ulong[(changes.Count + 63) / 64];
            var starts = new int[masks.Length];
            var count = 0;
            var previous = '\0';
            for (var i = 0; i < changes.Count; i++)
            {
                if ((i & 63) == 0)
                {
                    starts[i >> 6] = count;
                }
                var current = changes.BitAt(i, bitOffset);
                if (current == previous)
                {
                    continue;
                }
                previous = current;
                masks[i >> 6] |= 1UL << (i & 63);
                count++;
            }
            return count == changes.Count ? null : new(masks, starts, count);
        }
    }
}
