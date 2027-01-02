namespace StudioX.Engine;

using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using StudioX.Foundation;

/// <summary>Cpu 是器件声明，OCR_RVCT 是 Target 选中的链接窗口。不能用整片容量覆盖用户的固件偏移。</summary>
internal static class LegacyMdkCpu
{
    // ARM 的 IROM1 是装载窗口，允许按已核对的目标配置将镜像装入 SRAM。
    internal static bool IsSramAddress(uint origin) => origin is >= 0x20000000 and < 0x40000000;

    internal readonly record struct Region(uint Origin, uint Bytes)
    {
        internal ulong End => (ulong)Origin + Bytes;
        internal bool Contains(Region other) => Origin <= other.Origin && other.End <= End;
        internal bool Overlaps(Region other) => Origin < other.End && other.Origin < End;
    }

    internal static (string[] Flags, Region Flash, Region Ram, Region ExtraRam) Read(string cpu, XElement? ads,
        XElement? linker = null, bool allowSramImage = false)
    {
        if (cpu.Length > 4096 || Regex.IsMatch(cpu, @"\bEBIG\b", RegexOptions.IgnoreCase) ||
            Enabled("BigEnd", "nSecure", "Ro1Chk", "Ro2Chk", "Ro3Chk", "Ra1Chk", "Ra2Chk", "Ra3Chk", "Ir2Chk") ||
            Flag("Ir2Chk") != "0" && Regex.IsMatch(cpu, @"\bIROM2\b", RegexOptions.IgnoreCase))

        {
            throw Invalid("不支持大端、安全域、多段 Flash 或外部存储区的 MDK 目标。");
        }
        if (Flag("Ir1Chk") == "0" || Flag("Im1Chk") == "0")

        {
            throw Invalid("目标未启用主 IROM 或 IRAM。");
        }
        if (Enabled("NoZi1", "NoZi2", "NoZi3", "NoZi4", "NoZi5"))

        {
            throw Invalid("目标声明了不初始化的 RAM 区，不能使用默认清零启动流程。");
        }

        var flags = ReadFlags(cpu, Flag("AdsCpuType"), Flag("RvdsVP"));
        var table = ads?.Element("OnChipMemories");
        var ram = ReadWindow("IRAM", "OCR_RVCT9");
        var flash = ReadWindow("IROM", "OCR_RVCT4");
        if (flash.Overlaps(ram))

        {
            throw Invalid("MDK 的代码和数据地址重叠。");
        }
        // 老版 MDK 允许不用 Target 布局，直接声明 RO/RW 基址。只接受与已核实主区起点相同的配置。
        if (linker?.Element("umfTarg")?.Value.Trim() == "0" &&
            (linker.Element("useFile")?.Value.Trim() != "0" || Enabled("Im2Chk") ||
             Number(linker.Element("TextAddressRange")?.Value ?? "") != flash.Origin ||
             Number(linker.Element("DataAddressRange")?.Value ?? "") != ram.Origin))

        {
            throw Invalid("链接器的代码或数据地址与目标主 IROM / IRAM 不一致，不能直接转换。");
        }
        // 某些器件包把 SRAM1/2 分开列出。即使物理地址连续，也不能跨区挪动初始栈或吞掉预留空间。
        var second = default(Region);
        if (Enabled("Im2Chk"))
        {
            second = ReadWindow("IRAM2", "OCR_RVCT10");
            var ccm = second.Origin == 0x10000000 && second.End <= 0x20000000;
            var split = CpuRegion(cpu, "IRAM") is { } first && CpuRegion(cpu, "IRAM2") is { } next &&
                first.End == next.Origin && next.End <= 0x40000000;
            if (!flags.Contains("-mcpu=cortex-m4") || ram.Origin < 0x20000000 || !ccm && !split ||
                second.Overlaps(flash) || second.Overlaps(ram))

            {
                throw Invalid("无法将启用的 IRAM2 确认为独立 CCM 或分段 SRAM，请检查各区声明及边界。");
            }
        }
        return (flags, flash, ram, second);

        string Flag(string key) => ads?.Element(key)?.Value.Trim() ?? "";
        bool Enabled(params string[] keys) => keys.Any(key => Flag(key) == "1");

        Region ReadWindow(string name, string window)
        {
            var physical = CpuRegion(cpu, name);
            var declared = FromXml(table?.Element(name));
            var active = FromXml(table?.Element(window));
            var region = active ?? declared ?? physical ?? throw Invalid($"无法确认 {name} 的起址与容量。");
            // SRAM IAP 仍用 IROM1 表示代码窗口。仅在器件、Cpu 与片上内存表均可复核时允许独立 RAM 装载。
            if (name == "IROM" && IsSramAddress(region.Origin))
            {
                if (!allowSramImage || active == null || region.End > 0x40000000 ||
                    CpuRegion(cpu, "IRAM") is not { } memory || FromXml(table?.Element("IRAM")) is not { } onChip ||
                    !memory.Contains(region) || !onChip.Contains(region))

                {
                    throw Invalid("SRAM 装载窗口须经器件核对，且在 Cpu 和片上内存表的主 IRAM 范围内。");
                }
                return region;
            }
            if (physical is { } range && !range.Contains(region) || declared is { } chip && !chip.Contains(region))

            {
                throw Invalid($"目标 {window} 的起址或容量超出 {name} 声明。");
            }
            return region;
        }
    }

    private static string[] ReadFlags(string cpu, string selected, string fpu)
    {
        var match = Regex.Matches(cpu, @"\bCPUTYPE\(\s*""([^""]+)""\s*\)", RegexOptions.IgnoreCase);
        var core = selected.Trim('"').ToLowerInvariant().Replace("m0+", "m0plus", StringComparison.Ordinal);
        if (match.Count > 1)
        {
            throw Invalid("目标包含多个 CPUTYPE。");
        }
        if (match.Count == 1)
        {
            var device = match[0].Groups[1].Value.ToLowerInvariant().Replace("m0+", "m0plus", StringComparison.Ordinal);
            if (core.Length != 0 && device != core)
            {
                throw Invalid($"MDK 目标内核 {core} 与器件 {device} 冲突。");
            }
            core = device;
        }
        var option = "-mcpu=" + core;
        var hardware = Regex.IsMatch(cpu, @"\bFPU2\b", RegexOptions.IgnoreCase);
        // 旧 F103 例程可能遗留 RvdsVP=2。必须有对应的物理内核和 FPU 声明才开启硬浮点。
        if (!hardware && core is "cortex-m0" or "cortex-m0plus" or "cortex-m3" or "cortex-m23")

        {
            return [option, "-mthumb"];
        }
        if (core is "cortex-m4" or "cortex-m7" or "cortex-m33")
        {
            if (fpu == "0" || !hardware && fpu.Length == 0)

            {
                return [option, "-mthumb", "-mfloat-abi=soft"];
            }
            // M4 教学工程用 RvdsVP=1 关闭硬浮点。保留已声明的 CP10/11 能力供启动序列核对。
            if (core == "cortex-m4" && hardware && fpu == "1")

            {
                return [option, "-mthumb", "-mfpu=fpv4-sp-d16", "-mfloat-abi=soft"];
            }
            if (hardware && fpu is "" or "2")

            {
                return [option, "-mthumb", core == "cortex-m4" ? "-mfpu=fpv4-sp-d16" : "-mfpu=fpv5-sp-d16", "-mfloat-abi=hard"];
            }
        }
        throw Invalid($"无法确认 MDK 内核 {core} 的浮点 ABI，请核对 Cpu 和 RvdsVP。");
    }

    internal static Region? CpuRegion(string cpu, string name)
    {
        // Keil 旧版为首地址-末地址（含末字节），新版为首地址,字节数。
        var regions = Regex.Matches(cpu, $@"\b{name}\s*\(([^()]*)\)", RegexOptions.IgnoreCase);
        if (regions.Count == 0)
        {
            return null;
        }
        if (regions.Count != 1)
        {
            throw Invalid($"MDK Cpu 含重复的 {name}。");
        }
        var data = regions[0].Groups[1].Value;
        var split = data.IndexOfAny([',', '-']);
        if (split <= 0)
        {
            throw Invalid($"无法读取 {name} 地址。");
        }
        var first = Number(data[..split]);
        var last = Number(data[(split + 1)..]);
        return RegionOf(first, data[split] == '-' ? (long)last - first + 1 : last);
    }

    private static Region? FromXml(XElement? element)
    {
        if (element == null)
        {
            return null;
        }
        var address = element.Element("StartAddress")?.Value.Trim() ?? "";
        var size = element.Element("Size")?.Value.Trim() ?? "";
        if (size.Length == 0 && address.Length == 0)
        {
            return null;
        }
        var start = Number(address);
        var bytes = Number(size);
        return bytes == 0 && start == 0 ? null : RegionOf(start, bytes);
    }

    private static uint Number(string value)
    {
        var text = value.AsSpan().Trim();
        var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (uint.TryParse(hex ? text[2..].TrimStart() : text, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
            CultureInfo.InvariantCulture, out var result))
        {
            return result;
        }
        throw Invalid($"MDK 内存字段不是有效的无符号整数：{value}。");
    }

    private static Region RegionOf(uint origin, long size) =>
        size is > 0 and <= uint.MaxValue && origin + size <= 1L << 32 ? new(origin, (uint)size) :
            throw Invalid("MDK 内存区域长度无效或地址溢出。");

    private static StudioXException Invalid(string message) => new("MDK_MEMORY", message);
}
