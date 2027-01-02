namespace StudioX.Engine;

using StudioX.Packages;

// 只描述链接器的地址窗口，不能据此推断实际装配的外部 RAM 容量。
internal sealed record LegacyMdkRamPool(uint Origin, uint TableOrigin, ulong End)
{
    internal (uint TableEnd, uint Start)? Heap
    {
        get; init;
    }

    internal bool Contains(uint start, uint length)
    {
        var end = (ulong)start + length;
        if (length == 0)
        {
            return false;
        }
        // 链接器可以合并相邻 NOLOAD 段。合并前后都必须落在池、表或堆的真实边界上。
        if (Heap is { } heap)

        {
            return (start == Origin || start == TableOrigin || start == heap.Start) &&
                            (end == TableOrigin || end == heap.TableEnd || end == End);
        }
        if (Origin == TableOrigin)
        {
            return start == Origin && end == End;
        }
        return (start == Origin && end >= TableOrigin || start == TableOrigin) && end <= End;
    }
}

/// <summary>物理器件配置始终用于探针识别。只有 ELF 检查采用这个经擦除边界收窄的应用窗口。</summary>
internal sealed record LegacyMdkPartition(uint Origin, uint Bytes, uint RamOrigin, uint RamBytes)
{
    internal DeviceDefinition ForImage(DeviceDefinition device) => device with
    {
        FlashOrigin = Origin,
        FlashBytes = Bytes,
        RamOrigin = RamOrigin,
        RamBytes = RamBytes
    };

    internal string Description(uint physicalOrigin) =>
        $"可写 Flash 0x{Origin:X8}–0x{Origin + Bytes - 1:X8}，主 RAM 0x{RamOrigin:X8}–0x{RamOrigin + RamBytes - 1:X8}。" +
        (Origin == physicalOrigin ? "" : "请核对引导程序和向量表重定位，复位仍从芯片原启动位置执行。");

    internal static bool TryResolve(Stm32DownloadCatalog.Profile chip, VendorBuildPlan plan, out LegacyMdkPartition? partition)
    {
        partition = null;
        var flash = new LegacyMdkCpu.Region(plan.FlashOrigin, plan.FlashBytes);
        var ram = new LegacyMdkCpu.Region(plan.RamOrigin, plan.RamBytes);
        var physical = new LegacyMdkCpu.Region(chip.FlashOrigin, chip.FlashBytes);
        var sram = new LegacyMdkCpu.Region(chip.RamOrigin, chip.RamBytes);
        if (flash == physical && ram == sram)
        {
            return true;
        }
        if (flash.Bytes == 0 || ram.Bytes == 0 || !physical.Contains(flash) || !sram.Contains(ram))
        {
            return false;
        }

        // PM0075 / PM0068 与 RM0090 的单一已知布局。未知型号、可切换布局和空洞不据容量推测擦除粒度。
        var f1 = chip.Id.StartsWith("STM32F103", StringComparison.Ordinal);
        var f4 = chip.Id[..9] is "STM32F405" or "STM32F407" or "STM32F415" or "STM32F417";
        if (!f1 && !f4)
        {
            return false;
        }
        uint RoundDown(uint address)
        {
            var offset = address - physical.Origin;
            var unit = f1 ? (physical.Bytes <= 128 * 1024 ? 1024u : 2048u)
                : offset < 0x10000 ? 0x4000u : offset < 0x20000 ? 0x10000u : 0x20000u;
            return address - offset % unit;
        }

        // ELF 允许稀疏段。即便驱动按首尾连续擦除，也必须全部落在此区内。
        // 末端未对齐时保留最后一个不完整扇区，不能为了凑齐扇区扩大擦写范围。
        var end = RoundDown(checked((uint)flash.End));
        if (RoundDown(flash.Origin) != flash.Origin || end <= flash.Origin)
        {
            return false;
        }
        partition = new(flash.Origin, end - flash.Origin, ram.Origin, ram.Bytes);
        return true;
    }
}
