namespace StudioX.Engine;

using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>容量取自 MEMORY 表；占用取 ELF PT_LOAD 地址区间的并集，独立段之间未分配的空洞不计入。</summary>
public static partial class BuildMemoryAnalyzer
{
    private const int MaximumFileBytes = 128 * 1024 * 1024;

    public static async Task<IReadOnlyList<BuildMemoryRegion>> AnalyzeAsync(string elfPath, string mapPath, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(mapPath))
        {
            throw new InvalidDataException("缺少同名 .map 文件，请在链接选项中生成 MAP 后重新编译。");
        }
        var regions = new List<BuildMemoryRegion>();
        using (var reader = new StreamReader(mapPath))
        {
            if (reader.BaseStream.Length > MaximumFileBytes)
            {
                throw new InvalidDataException("MAP 文件过大，暂不分析。");
            }
            var lines = new BufferedLineReader(reader, MaximumFileBytes, requireTerminator: false, acceptCarriageReturn: true);
            var inMemory = false;
            while (await lines.ReadAsync(token).ConfigureAwait(false) is { } line)
            {
                if (line.Span.Trim().SequenceEqual("Memory Configuration"))
                {
                    inMemory = true;
                    continue;
                }
                if (!inMemory)
                {
                    continue;
                }
                if (line.Span.StartsWith("Linker script and memory map", StringComparison.Ordinal))
                {
                    break;
                }
                var match = RegionLine().Match(line.ToString());
                if (!match.Success || match.Groups[1].Value == "*default*")
                {
                    continue;
                }
                var origin = ulong.Parse(match.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                var length = ulong.Parse(match.Groups[3].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (length > ulong.MaxValue - origin)
                {
                    throw new InvalidDataException("MAP 内存区域超出地址范围。");
                }
                regions.Add(new(match.Groups[1].Value, origin, length, 0));
            }
        }
        if (regions.Count == 0)
        {
            throw new InvalidDataException("MAP 中没有 GNU ld MEMORY 区域表，无法确定各区域容量。");
        }
        // 保持 MAP 的展示顺序，只把下标按地址排序。零容量区域在同一起点的非空区域之前。
        var order = Enumerable.Range(0, regions.Count).OrderBy(i => regions[i].Origin).ThenBy(i => regions[i].Capacity).ToArray();
        for (var i = 1; i < order.Length; i++)
        {
            var previous = regions[order[i - 1]];
            if (regions[order[i]].Origin < previous.Origin + previous.Capacity)
            {
                throw new InvalidDataException("链接内存区域存在重叠或别名，无法唯一归属占用。");
            }
        }

        using var stream = new FileStream(elfPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        var fileLength = (ulong)stream.Length;
        if (fileLength > MaximumFileBytes)
        {
            throw new InvalidDataException("ELF 文件过大，暂不分析。");
        }
        return await AnalyzeElfAsync(stream, fileLength, regions, order, token).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<BuildMemoryRegion>> AnalyzeElfAsync(Stream stream, ulong fileLength,
        List<BuildMemoryRegion> regions, int[] order, CancellationToken token)
    {
        // 只需 ELF 头和程序头表。段内容仍按同一文件句柄的实际长度核对，不为调试信息分配内存。
        var elf = new byte[64];
        await stream.ReadExactlyAsync(elf.AsMemory(0, (int)Math.Min(fileLength, 64)), token).ConfigureAwait(false);
        if (fileLength < 52 || elf[0] != 0x7f || elf[1] != 'E' || elf[2] != 'L' || elf[3] != 'F' ||
            elf[4] is not (1 or 2) || elf[5] != 1 || U16(elf, 16) != 2)
        {
            throw new InvalidDataException("仅支持小端 ELF32 / ELF64 可执行固件。");
        }
        var wide = elf[4] == 2;
        if (wide && fileLength < 64)
        {
            throw new InvalidDataException("ELF 文件头不完整。");
        }
        var offset = wide ? U64(elf, 32) : U32(elf, 28);
        var stride = U16(elf, wide ? 54 : 42);
        var count = U16(elf, wide ? 56 : 44);
        if (count is 0 or 0xffff || stride < (wide ? 56 : 32) || offset < (wide ? 64UL : 52UL) ||
            offset > fileLength || (ulong)stride * count > fileLength - offset)
        {
            throw new InvalidDataException("ELF 加载段表无效或不受支持。");
        }
        var loads = 0;
        var allocations = regions.Select(_ => new List<(ulong Start, ulong End)>()).ToArray();
        stream.Position = (long)offset;
        var rowsPerBlock = Math.Min(count, Math.Max(1, 16384 / stride));
        var table = new byte[rowsPerBlock * stride];
        for (var i = 0; i < count; i++)
        {
            var row = i % rowsPerBlock * stride;
            if (row == 0)
            {
                token.ThrowIfCancellationRequested();
                var size = Math.Min(rowsPerBlock, count - i) * stride;
                await stream.ReadExactlyAsync(table.AsMemory(0, size), token).ConfigureAwait(false);
            }
            if (U32(table, row) != 1)
            {
                continue;
            }
            var fileOffset = wide ? U64(table, row + 8) : U32(table, row + 4);
            var virtualAddress = wide ? U64(table, row + 16) : U32(table, row + 8);
            var physicalAddress = wide ? U64(table, row + 24) : U32(table, row + 12);
            var fileSize = wide ? U64(table, row + 32) : U32(table, row + 16);
            var memorySize = wide ? U64(table, row + 40) : U32(table, row + 20);
            if (fileSize > memorySize || fileOffset > fileLength || fileSize > fileLength - fileOffset)
            {
                throw new InvalidDataException("ELF 加载段越界。");
            }
            // VMA 包括 BSS、NOLOAD、堆栈预留；LMA 只计有文件内容的字节，避免把 BSS 算进 Flash。
            Include(virtualAddress, memorySize);
            if (physicalAddress != virtualAddress)
            {
                Include(physicalAddress, fileSize);
            }
            loads++;
        }
        if (loads == 0)
        {
            throw new InvalidDataException("ELF 中没有加载段。");
        }
        for (var index = 0; index < regions.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            // 顶部固定栈与底部数据之间通常留给动态堆；不能用最高地址把整片 RAM 算满。
            // 合并重叠范围，避免同一区域的 VMA、LMA 或重叠加载段重复计数。
            ulong used = 0, end = 0;
            foreach (var interval in allocations[index].OrderBy(a => a.Start))
            {
                var start = Math.Max(end, interval.Start);
                if (interval.End > start)
                {
                    used = checked(used + (interval.End - start));
                }
                end = Math.Max(end, interval.End);
            }
            regions[index] = regions[index] with
            {
                Used = used
            };
        }
        return regions;

        void Include(ulong start, ulong length)
        {
            if (length == 0)
            {
                return;
            }
            var low = 0;
            var high = order.Length;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                if (regions[order[middle]].Origin <= start)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }
            var index = low == 0 ? -1 : order[low - 1];
            if (index < 0 || start >= regions[index].Origin + regions[index].Capacity)
            {
                throw new InvalidDataException($"加载段 0x{start:X} 没有对应的 MEMORY 区域。");
            }
            if (length > regions[index].Origin + regions[index].Capacity - start)
            {
                throw new InvalidDataException($"加载段 0x{start:X} 超出 {regions[index].Name} 区域容量。");
            }
            allocations[index].Add((start, start + length));
        }
    }
    private static ushort U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));
    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
    private static ulong U64(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset, 8));
    [GeneratedRegex(@"^\s*(\S+)\s+0x([0-9a-fA-F]+)\s+0x([0-9a-fA-F]+)(?:\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex RegionLine();
}
