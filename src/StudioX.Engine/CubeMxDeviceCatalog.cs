namespace StudioX.Engine;

using System.Collections.Frozen;
using System.Text.Json;
using StudioX.Foundation;

/// <summary>扩展系列用 CubeMX 的具体 RefName 匹配。共享选择器只能佐证，不能独立确定容量。</summary>
internal static class CubeMxDeviceCatalog
{
    internal sealed record Entry(string Part, string Selector, string Id, string Series, string Core, uint FlashKiB,
        string? Block, string? Cmsis, bool Fpu, uint RamOrigin, uint RamBytes, int Die, uint IdRegister,
        uint SizeRegister, string? Script, bool Split)
    {
        private Stm32DownloadCatalog.Profile? profile;
        public bool SelectableBanks => Die == 0x469 && FlashKiB is 128 or 256;
        public Stm32DownloadCatalog.Profile? Profile => Block is not null || Script is null || Cmsis is null ? null :
            LazyInitializer.EnsureInitialized(ref profile, () => new Stm32DownloadCatalog.Profile(Id, Cmsis, "arm",
                0x08000000, checked(FlashKiB * 1024), RamOrigin, RamBytes, TargetScript(this))
            {
                Core = Core,
                HasFpu = Fpu
            });
    }

    private sealed record Catalog(int Version, Entry[] Devices);
    private static readonly Lazy<FrozenDictionary<string, Entry>> Data = new(Load);

    private static FrozenDictionary<string, Entry> Load()
    {
        using var input = typeof(CubeMxDeviceCatalog).Assembly.GetManifestResourceStream("StudioX.Engine.Resources.stm32-cubemx.json")!;
        var catalog = JsonSerializer.Deserialize<Catalog>(input, JsonStore.Options)!;
        if (catalog.Version != 1)
        {
            throw new StudioXException("CUBEMX_CATALOG", "不支持的 STM32 器件目录版本。");
        }
        var entries = catalog.Devices.ToDictionary(item => item.Part, StringComparer.OrdinalIgnoreCase);
        foreach (var group in catalog.Devices.GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase))
        {
            // G4 的特殊 Z 等后缀可能缩小可用程序区，不能先裁掉封装再套普通型号。
            if (group.Select(item => (item.Core, item.Fpu, item.Cmsis, item.Die, item.FlashKiB, item.RamOrigin,
                item.RamBytes, item.Script, item.Split, item.Block)).Distinct().Count() == 1)
            {
                entries.TryAdd(group.Key, group.First());
            }
        }
        return entries.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    internal static Entry? Resolve(string part)
    {
        if (part.Length is < 9 or > 18 || !part.StartsWith("STM32", StringComparison.OrdinalIgnoreCase) ||
            part.StartsWith("STM32F1", StringComparison.OrdinalIgnoreCase) || part.StartsWith("STM32F4", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (part.EndsWith("TR", StringComparison.OrdinalIgnoreCase) && part.Length >= 15)
        {
            part = part[..^2];
        }
        // 仅把明确的温度等级还原成目录的 x。保留封装、密度、修订和安全选项后缀。
        var position = part.StartsWith("STM32WBA", StringComparison.OrdinalIgnoreCase) ? 13 : 12;
        if (part.Length > position && char.IsAsciiDigit(part[position]))
        {
            part = part[..position] + "x" + part[(position + 1)..];
        }
        return Data.Value.GetValueOrDefault(part);
    }

    // G47/G48 的小容量版本可能配置成两个分离的 bank。仅看容量无法确定第二段的位置。
    // 初始配置按连续区间防守，检查完整 ELF 后由实际装载地址收窄或解除 DBANK 限制。
    internal static DownloadConfiguration BindImage(DownloadConfiguration configuration, bool? dualBank)
    {
        if (Resolve(configuration.Device.Id) is not { SelectableBanks: true } entry)
        {
            return configuration;
        }
        return configuration with
        {
            TargetScriptText = TargetScript(entry, dualBank)
        };
    }

    private static string TargetScript(Entry entry, bool? dualBank = false)
    {
        // 只插入内嵌清单中的固定字段，不将 .ioc 文本作为 Tcl 执行。F2 早期共享 ID，额外核对 CPUID。
        var cpu = entry.Core switch
        {
            "Cortex-M0" => 0xC20,
            "Cortex-M0+" => 0xC60,
            "Cortex-M3" => 0xC23,
            "Cortex-M4" => 0xC24,
            "Cortex-M7" => 0xC27,
            "Cortex-M33" => 0xD21,
            _ => throw new StudioXException("CUBEMX_CATALOG", "未验证的 STM32 内核。")
        };
        var size = entry.Die switch
        {
            0x429 => "[expr {$raw & 0xff}]",
            0x436 => "[expr {$raw == 0 ? 384 : ($raw == 1 ? 256 : 0)}]",
            _ => "$raw"
        };
        var protection = entry.Core == "Cortex-M33" ? """
            set optr [studiox_read 0x40022040 32]
            if {($optr & 0x80000000) != 0} {error "STUDIOX_STM32_TZEN Expected TZEN disabled for a non-secure image"}
            if {($optr & 0xff) != 0xaa} {error "STUDIOX_STM32_RDP Expected RDP level 0"}
            """ : "";
        var bankCheck = entry.SelectableBanks && dualBank.HasValue ? $$"""
            set dbank [expr {([studiox_read 0x40022020 32] >> 22) & 1}]
            if {$dbank != {{(dualBank.Value ? 1 : 0)}}} {error "STUDIOX_STM32_DBANK Expected {{entry.Id}} DBANK={{(dualBank.Value ? 1 : 0)}} for this image, got $dbank. Check linker script."}
            """ : "";
        return FormattableString.Invariant($$"""
            set WORKAREASIZE {{Math.Min(2048u, entry.RamBytes)}}
            source [find target/{{entry.Script}}.cfg]
            set _TARGETNAME [target current]
            $_TARGETNAME configure -event reset-init {}
            $_TARGETNAME configure -event reset-start {}
            proc studiox_read {address width} {
                if {[catch {read_memory $address $width 1} data] || [llength $data] != 1} {
                    error "STUDIOX_TARGET_READ {{entry.Id}} at $address: $data"
                }
                return [lindex $data 0]
            }
            proc studiox_check_target {} {
                set cpu [expr {([studiox_read 0xe000ed00 32] >> 4) & 0xfff}]
                if {$cpu != 0x{{cpu:x3}}} {error "Expected {{entry.Id}} / {{entry.Core}}, got CPUID part $cpu"}
                set id [expr {[studiox_read 0x{{entry.IdRegister:x8}} 32] & 0xfff}]
                if {$id != 0x{{entry.Die:x3}}} {error "Expected {{entry.Id}} device ID 0x{{entry.Die:x3}}, got $id"}
                {{protection}}
                set raw [studiox_read 0x{{entry.SizeRegister:x8}} 16]
                set kb {{size}}
                if {$kb != {{entry.FlashKiB}}} {error "Expected {{entry.Id}} Flash {{entry.FlashKiB}} KiB, got $kb KiB"}
                {{bankCheck}}
            }
            """);
    }
}
