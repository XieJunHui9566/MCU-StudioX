namespace StudioX.Engine;

using System.Buffers.Binary;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>按 ELF 的实际物理装载地址检查擦写范围，包括 RAM .data 的 Flash 装载映像。</summary>
internal static class FirmwareImage
{
    public static ulong Validate(byte[] bytes, string format, DeviceDefinition device)
        => Validate(bytes, format, device, out _);

    public static ulong Validate(byte[] bytes, string format, DeviceDefinition device, out bool? dualBank,
        bool strictArmLayout = false, LegacyMdkRamPool[]? ramPools = null)
    {
        dualBank = null;
        if (device.OpenOcd?.ApplicationFlashBytes is { } applicationBytes)
        {
            if (applicationBytes == 0 || applicationBytes > device.FlashBytes)
            {
                Fail("应用 Flash 范围配置无效。");
            }
            device = device with
            {
                FlashBytes = applicationBytes
            };
        }
        var layout = device.OpenOcd?.TargetScript == "" ? CubeMxDeviceCatalog.Resolve(device.Id) : null;
        var origin = (ulong)device.FlashOrigin;
        var limit = origin + device.FlashBytes;
        var firstBankEnd = origin + device.FlashBytes / 2;
        var contiguous = layout?.Split != true;
        var separated = !contiguous || layout?.SelectableBanks == true;
        var secondBank = origin + (layout?.Split == true ? 0x100000UL : 0x40000UL);
        void CheckRange(ulong start, ulong end)
        {
            // 所有 PT_LOAD 必须在同一种物理布局下都成立，不能各取一种布局绕过空洞。
            contiguous &= start >= origin && end <= limit;
            separated &= (start >= origin && end <= firstBankEnd) ||
                (start >= secondBank && end <= secondBank + device.FlashBytes / 2);
            if (!contiguous && !separated)
            {
                Fail($"固件装载段 0x{start:X8}–0x{end - 1:X8} 超出器件应用 Flash 范围或跨越存储空洞，请检查链接脚本。");
            }
        }
        if (format == "bin")
        {
            if (bytes.Length == 0 || bytes.Length > device.FlashBytes)
            {
                Fail("固件大小超出器件应用 Flash 范围。");
            }
            CheckRange(origin, origin + (ulong)bytes.Length);
            dualBank = contiguous == separated ? null : separated;
            return (ulong)bytes.Length;
        }
        if (format != "elf" || bytes.Length < 52 || bytes[0] != 0x7f || bytes[1] != 'E' || bytes[2] != 'L' || bytes[3] != 'F' ||
            bytes[4] != 1 || bytes[5] != 1 || bytes[6] != 1 || U16(bytes, 16) != 2 ||
            U16(bytes, 18) != (device.Architecture == "arm" ? 40 : device.Architecture == "riscv" ? 243 : -1) || U32(bytes, 20) != 1)
        {
            Fail("需要与器件架构匹配的 32 位小端 ELF 可执行固件。");
        }
        var offset = U32(bytes, 28);
        var size = U16(bytes, 42);
        var count = U16(bytes, 44);
        if (size != 32 || count == 0 || (ulong)offset + (ulong)size * count > (ulong)bytes.Length)
        {
            Fail("ELF 段表无效。");
        }
        var ranges = new List<(ulong Start, ulong End)>();
        List<(uint Start, ulong End)>? reservations = strictArmLayout && ramPools?.Any(p => p.Heap != null) == true ? [] : null;
        var vectors = false;
        var resetCode = false;
        var entryPoint = U32(bytes, 24);
        for (var index = 0; index < count; index++)
        {
            var row = checked((int)offset + index * size);
            if (U32(bytes, row) != 1)
            {
                continue;
            } // PT_LOAD；调试信息和 BSS 不写入 Flash。
            var fileOffset = U32(bytes, row + 4);
            var address = U32(bytes, row + 12);
            var length = U32(bytes, row + 16);
            var memoryLength = U32(bytes, row + 20);
            var virtualAddress = U32(bytes, row + 8);
            // 显式静态池只允许原地址、读写且不可执行的 NOLOAD 段。任何实际数据仍须通过 Flash 范围检查。
            if (strictArmLayout && memoryLength > 0 && ramPools is { Length: > 0 } &&
                ramPools.Any(p => virtualAddress < p.End && (ulong)virtualAddress + memoryLength > p.Origin))
            {
                // 片内数组位于合法 SRAM 中，属性或长度不符时不能再按普通 BSS 放行。
                if (length != 0 || address != virtualAddress || U32(bytes, row + 24) != 6 ||
                    !ramPools.Any(p => p.Contains(address, memoryLength)))

                {
                    Fail("MDK 转换映像中的固定地址数据段长度、属性或地址不符，或与其他数据段重叠。");
                }
                if (reservations != null)
                {
                    var last = (ulong)address + memoryLength;
                    if (reservations.Any(r => address < r.End && last > r.Start))

                    {
                        Fail("MDK 转换映像中的固定地址预留区相互重叠。");
                    }
                    reservations.Add((address, last));
                }
                continue;
            }
            if (strictArmLayout && memoryLength > 0 && (virtualAddress != address || memoryLength != length) &&
                (virtualAddress < device.RamOrigin || (ulong)virtualAddress + memoryLength > (ulong)device.RamOrigin + device.RamBytes))

            {
                Fail("ELF 的运行时数据段超出目标主 SRAM。");
            }
            if (length == 0)
            {
                continue;
            }
            var end = (ulong)address + length;
            if (length > memoryLength || (ulong)fileOffset + length > (ulong)bytes.Length)
            {
                Fail("ELF 装载段超出所选器件应用 Flash 范围，或固件文件损坏；请检查链接脚本。");
            }
            CheckRange(address, end);
            if (strictArmLayout && virtualAddress == address)
            {
                // 仅对本工具生成的启动布局施加额外约束，不能用相同架构的任意 ELF 替代。
                if (address == origin && length >= 64)
                {
                    var start = checked((int)fileOffset);
                    vectors = U32(bytes, start) == (ulong)device.RamOrigin + device.RamBytes &&
                        U32(bytes, start + 4) == entryPoint && (entryPoint & 1) != 0;
                }
                var reset = entryPoint & ~1U;
                resetCode |= (U32(bytes, row + 24) & 1) != 0 && reset >= origin + 64 && reset >= address && reset < end;
            }
            if (ranges.Any(range => address < range.End && end > range.Start))
            {
                Fail("ELF 装载段相互重叠。");
            }
            ranges.Add((address, end));
        }
        if (reservations != null)
        {
            foreach (var pool in ramPools!)
            {
                if (pool.Heap is not { } heap)
                {
                    continue;
                }
                if (!Covered(pool.Origin, pool.TableOrigin) || !Covered(pool.TableOrigin, heap.TableEnd) ||
                    !Covered(heap.Start, pool.End))

                {
                    Fail("MDK 转换映像缺少完整的外部内存池、管理表或 LVGL 堆预留区。");
                }
            }
            bool Covered(uint start, ulong end) => reservations.Any(r => r.Start <= start && r.End >= end);
        }
        if (strictArmLayout && !(vectors && resetCode))

        {
            Fail("ELF 的向量表、初始栈、Thumb 复位地址或程序入口不一致，请重新编译。");
        }
        var entry = entryPoint & ~1U;
        if (ranges.Count == 0 || !ranges.Any(range => entry >= range.Start && entry < range.End))
        {
            Fail("ELF 未包含有效的 Flash 程序入口。");
        }
        dualBank = contiguous == separated ? null : separated;
        return ranges.Aggregate(0UL, (sum, range) => checked(sum + range.End - range.Start));
    }
    private static ushort U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));
    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
    private static void Fail(string message) => throw new StudioXException("DOWNLOAD_IMAGE", message);
}
