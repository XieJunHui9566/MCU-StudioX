namespace StudioX.Engine;

using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>MDK 描述的编译窗口和芯片物理范围分别核对。宏和启动文件只佐证目标，不能据此猜料号。</summary>
internal static class LegacyMdkHardware
{
    internal const string SramRestriction = "此目标由引导程序装入 SRAM，不能按 Flash 固件下载或调试。";

    internal static void CheckVendor(string device, string vendor, string pack)
    {
        // 旧工程可能沿用了上一块板的器件包。只检查明确的厂商声明，不从自由文本推断芯片。
        var family = vendor.ToUpperInvariant() switch
        {
            "STMICROELECTRONICS" => "STM32",
            "ARTERYTEK" => "AT32",
            "GIGADEVICE" => "GD32",
            "PUYA" => "PY32",
            _ => null
        };
        var packName = pack.Split('.', 3);
        var known = new[] { "STM32", "AT32", "GD32", "PY32" };
        if (!known.Any(prefix => device.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        if (family != null && !device.StartsWith(family, StringComparison.OrdinalIgnoreCase) ||
            packName.Length > 1 && known.Any(prefix => packName[1].StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !device.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))

        {
            throw new StudioXException("MDK_CONFLICT", $"器件 {device} 与 MDK 厂商 {vendor} 或器件包 {pack} 不一致。");
        }
    }

    internal static void CheckTarget(string device, VendorBuildPlan plan)
    {
        var symbols = plan.Defines.Select(d => d.Split('=', 2)[0]).ToArray();
        var startup = Path.GetFileNameWithoutExtension(plan.Startup!)["startup".Length..].TrimStart('_');
        foreach (var symbol in symbols.Append(startup))
        {
            var family = Regex.Match(symbol, @"\A(?:STM32|GD32|AT32|PY32)(?=[A-Z][0-9])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (family.Success && !device.StartsWith(family.Value, StringComparison.OrdinalIgnoreCase))

            {
                throw Conflict(symbol);
            }
        }
        if (Stm32DownloadCatalog.FindProfile(device) is { } st)
        {
            var spl = SplGroup(device, st);
            foreach (var name in symbols.Append(startup))
            {
                if (Stm32DownloadCatalog.IsCmsisMacro(name) && !st.CmsisDefine.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    Regex.IsMatch(name, @"\ASTM32(?:F10X_(?:[LMH]D(?:_VL)?|XL|CL)|F40_41xxx|F427_437xx|F429_439xx)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
                    !name.Equals(spl, StringComparison.OrdinalIgnoreCase))

                {
                    throw Conflict(name);
                }
            }
        }
        if (VendorGdHardware.Find(device) is { } gd)
        {
            if (!gd.MatchesCpu(plan.CpuFlags) || plan.FlashBytes > gd.Target.FlashKiB * 1024 ||
                plan.RamBytes > gd.Target.RamKiB * 1024)

            {
                throw new StudioXException("MDK_CONFLICT", $"请核对 {device} 的内核、浮点 ABI 和存储容量。");
            }
            foreach (var symbol in symbols.Where(s => s.StartsWith("GD32", StringComparison.OrdinalIgnoreCase)))

            {
                if (!gd.Target.Symbols.Contains(symbol) && !(gd.Target.Series == "GD32G5x3" && symbol == "GD32G5X3"))

                {
                    throw Conflict(symbol);
                }
            }
        }

        StudioXException Conflict(string value) => new("MDK_CONFLICT", $"MDK 目标 {device} 与启动文件或器件宏 {value} 不一致。");
    }

    private static string? SplGroup(string device, Stm32DownloadCatalog.Profile st) => st.Id[..9] switch
    {
        "STM32F405" or "STM32F407" or "STM32F415" or "STM32F417" => "STM32F40_41xxx",
        "STM32F427" or "STM32F437" => "STM32F427_437xx",
        "STM32F429" or "STM32F439" => "STM32F429_439xx",
        _ => LegacyMdkReader.Stm32SplSymbol(device)
    };

    // 非标准分区可以构建，但不能以整片配置擦写。此处也用于实际准备探针时的再次核对。
    internal static string? Restriction(string device, VendorBuildPlan plan)
    {
        if (plan.Startup is not { } original)
        {
            return null;
        }
        if ((plan.Mdk?.MemoryOverlap ?? plan.CMakeTarget?.MemoryOverlap) is { } overlap)
        {
            return overlap;
        }
        var file = Path.GetFileName(original);
        const string layout = "链接窗口与核实的片内存储范围不一致，请检查 Bootloader 偏移、分区及容量。";
        var startup = $"启动文件 {file} 或器件宏未与 {device} 的硬件配置匹配。";
        if (Stm32DownloadCatalog.FindProfile(device) is { } st)
        {
            if (plan.FlashOrigin >= st.RamOrigin && (ulong)plan.FlashOrigin < (ulong)st.RamOrigin + st.RamBytes)

            {
                return SramRestriction;
            }
            if (!LegacyMdkPartition.TryResolve(st, plan, out _))
            {
                return layout;
            }
            bool Uses(string? group) => group != null &&
                Path.GetFileNameWithoutExtension(file).Equals($"startup_{group}", StringComparison.OrdinalIgnoreCase);
            return Uses(st.CmsisDefine) || Uses(SplGroup(device, st)) || Uses(st.Id) ? null : startup;
        }
        if (VendorGdHardware.Find(device) is { } gd)
        {
            if (!AtBase() || plan.FlashBytes != gd.Target.FlashKiB * 1024 || !gd.Target.MatchesRam(plan.RamBytes))
            {
                return layout;
            }
            return gd.Target.Startup.Equals(file, StringComparison.OrdinalIgnoreCase) &&
                gd.Target.Symbols.All(s => plan.Defines.Any(d => d.Split('=', 2)[0] == s)) ? null : startup;
        }
        var py = VendorPyHardware.FlashKiB(device);
        var artery = VendorHardware.ArteryMemory(device);
        if (py != 0 || artery != null)
        {
            var (flash, ram) = artery ?? (py * 1024, py * 128);
            if (!AtBase() || plan.FlashBytes != flash || plan.RamBytes != ram)
            {
                return layout;
            }
            try
            {
                VendorMdkProject.CheckTarget(device, file, plan.Defines);
            }
            catch (StudioXException error) when (error.Code == "VENDOR_CONFLICT")
            {
                return error.Message;
            }
            return null;
        }
        return $"{device} 缺少无歧义的器件和 Flash 驱动配置。";

        bool AtBase() => plan.FlashOrigin == 0x08000000 && plan.RamOrigin == 0x20000000;
    }
}
