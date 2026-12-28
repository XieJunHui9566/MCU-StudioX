namespace StudioX.Engine;

using System.Collections.Frozen;
using System.Text.Json;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>仅为没有自带下载配置的准确包和器件补充 CMSIS-DAP。工程内不写入脚本，也不改变调试资格。</summary>
internal static class DapTargetCatalog
{
    private sealed record Profile(string Pack, string Device, string Driver, string Core, uint Flash, uint Ram, uint Identity, bool Shared);
    private static readonly Lazy<FrozenDictionary<(string Pack, string Device), Profile>> Profiles = new(() =>
    {
        using var stream = typeof(DapTargetCatalog).Assembly.GetManifestResourceStream("StudioX.Engine.Resources.dap-targets.json")!;
        return JsonSerializer.Deserialize<Profile[]>(stream, JsonStore.Options)!.ToFrozenDictionary(p => (p.Pack, p.Device));
    });

    internal static DownloadConfiguration? Find(string packId, DeviceDefinition device)
    {
        if (device.OpenOcd is not null || device.Architecture != "arm" || device.ToolsetId != "arm.gnu" ||
            device.ToolsetVersion != "1.0.0" || device.CompilerId != "arm-gnu-15.2.rel1" ||
            !Profiles.Value.TryGetValue((packId, device.Id), out var profile) ||
            device.FlashOrigin != (profile.Driver == "gd32" ? 0x08000000u : 0) || device.FlashBytes != profile.Flash ||
            device.RamOrigin != 0x20000000 || device.RamBytes != profile.Ram ||
            !device.CpuFlags.Contains("-mcpu=cortex-" + profile.Core) ||
            device.CpuFlags.Count(flag => flag.StartsWith("-mcpu=", StringComparison.Ordinal)) != 1 ||
            !device.CpuFlags.Contains("-mthumb"))
        {
            return null;
        }
        var speed = profile.Driver == "samd21" ? 400 : 1000;
        var dap = new DebugProbeDefinition("cmsis-dap", "DAP-Link (CMSIS-DAP)", "interface/cmsis-dap.cfg", "swd", speed);
        var definition = new OpenOcdDefinition("", [dap], profile.Flash);
        return new(device with
        {
            OpenOcd = definition
        }, definition, new(dap.Id, speed), Script(profile, device.FlashOrigin));
    }

    private static string Script(Profile p, uint origin)
    {
        var setup = p.Driver switch
        {
            "samd21" => "source [find target/at91samdXX.cfg]",
            "samd51" => "source [find target/atsame5x.cfg]",
            "nrf52" => "source [find target/nordic/nrf52.cfg]",
            // 只注册主程序区。NuMicro 的参数、引导区、数据区不能成为下载目标。
            "numicro" => SingleBank("numicro", origin),
            "gd32" => SingleBank("stm32f1x", origin),
            _ => throw new InvalidDataException(p.Driver)
        };
        var core = p.Core switch
        {
            "m0" => 0xc20,
            "m0plus" => 0xc60,
            "m3" => 0xc23,
            "m4" => 0xc24,
            "m23" => 0xd20,
            _ => throw new InvalidDataException(p.Core)
        };
        // 所有插入值来自内嵌表和固定常量。先确认内核和厂商身份，再让驱动探测主 Flash。
        return FormattableString.Invariant($$"""
            set WORKAREASIZE {{Math.Min(2048u, p.Ram)}}
            {{setup}}
            proc studiox_read {addr width} {
                if {[catch {read_memory $addr $width 1} data] || [llength $data] != 1} {
                    error "STUDIOX_TARGET_READ {{p.Device}} at $addr: $data"
                }
                return [lindex $data 0]
            }
            proc studiox_match {actual expected field} {
                if {$actual != $expected} {
                    error "STUDIOX_TARGET_MISMATCH {{p.Device}} $field expected $expected got $actual"
                }
            }
            proc studiox_flash_bank {} {
                flash probe 0
                return [lindex [flash list] 0]
            }
            proc studiox_check_target {} {
                studiox_match [expr {([studiox_read 0xe000ed00 32] >> 4) & 0xfff}] 0x{{core:x}} CPU
                {{IdentityCheck(p)}}
                array set bank [studiox_flash_bank]
                studiox_match $bank(base) 0x{{origin:x8}} FlashBase
                studiox_match $bank(size) {{p.Flash}} FlashBytes
            }
            """);
    }

    private static string SingleBank(string driver, uint origin) => FormattableString.Invariant($$"""
        source [find target/swj-dp.tcl]
        swj_newdap studiox cpu -irlen 4
        dap create studiox.dap -chain-position studiox.cpu
        target create studiox.cpu cortex_m -dap studiox.dap
        studiox.cpu configure -work-area-phys 0x20000000 -work-area-size $WORKAREASIZE -work-area-backup 0
        flash bank studiox.flash {{driver}} 0x{{origin:x8}} 0 0 0 studiox.cpu
        reset_config none
        cortex_m reset_config sysresetreq
        """);

    private static string IdentityCheck(Profile p)
    {
        // 与随包 OpenOCD 的 numicro、stm32f1x、at91samd、atsame5 和 nrf5 驱动逐项对应。
        if (p.Driver == "numicro")
        {
            var system = p.Core == "m0" ? 0x50000000 : 0x40000000;
            var check = FormattableString.Invariant($"studiox_match [studiox_read 0x{system:x8} 32] 0x{p.Identity:x8} PDID");
            if (!p.Shared)
            {
                return check;
            }
            // 共享 APROM 的型号可能已划出 Data Flash。布局不明确时不按标称容量擦写。
            return FormattableString.Invariant($$"""
                {{check}}
                set df [studiox_read 0x{{system + 0xc014:x8}} 32]
                if {$df < {{p.Flash}} || $df > 0x100000} {error "STUDIOX_DATA_FLASH {{p.Device}} DFBA $df"}
                """);
        }
        if (p.Driver == "gd32")
        {
            var id = p.Core == "m23" ? 0x40015800 : 0xe0042000;
            var size = p.Core == "m4" ? 0x1ffff7cc : 0x1ffff7e0;
            // DEV_ID 相同并不代表同一器件组，同时要求 REV_ID 和出厂容量匹配。
            return FormattableString.Invariant($$"""
                studiox_match [expr {[studiox_read 0x{{id:x8}} 32] & 0xffff0fff}] 0x{{p.Identity:x8}} DBG_ID
                studiox_match [studiox_read 0x{{size:x8}} 16] {{p.Flash / 1024}} FlashKiB
                """);
        }
        if (p.Driver == "nrf52")
        {
            return FormattableString.Invariant($$"""
                studiox_match [studiox_read 0x10000100 32] 0x{{p.Identity:x}} PART
                studiox_match [studiox_read 0x1000010c 32] {{p.Ram / 1024}} RamKiB
                studiox_match [studiox_read 0x10000110 32] {{p.Flash / 1024}} FlashKiB
                """);
        }
        return FormattableString.Invariant($$"""
            studiox_match [expr {[studiox_read 0x41002018 32] & 0xffbf00ff}] 0x{{p.Identity:x8}} DID
            set param [studiox_read 0x41004008 32]
            studiox_match [expr {(8 << (($param >> 16) & 7)) * ($param & 0xffff)}] {{p.Flash}} NvmBytes
            """);
    }
}
