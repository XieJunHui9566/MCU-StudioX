namespace StudioX.Engine;

/// <summary>GD32EB 1.5.13 的片内 Flash 配置。SWD TAP 和驱动来自相应系列的 openocd_gdlink 配置。</summary>
internal sealed partial record VendorGdHardware(VendorGdTarget Target, string Driver, uint Tap, uint Density, string Checks)
{
    // 同一内核的 ID、同一容量甚至相同的 SWD TAP 都不能单独确定 Flash 控制器。
    // 仅接受明确的启动组，额外读取对应系列实际装载的保护字段。任何读错误都在 flash probe 前终止。
    internal static VendorGdHardware? Find(string id)
    {
        var target = VendorGdTarget.Find(id) ?? VendorGdTarget.FindMdk(id);
        return target switch
        {
            // GD32F30x Rev 3.0 §1.5、§2.4.7。1024/96 KiB 同时出现在 XD 和 CL，两组都需完整料号和 UID 绑定。
            {
                Series: "GD32F30x", Core: "cortex-m4", Fpu: "fpv4-sp-d16", FlashKiB: 1024, RamKiB: 96,
                Symbols: ["GD32F30X_CL" or "GD32F30X_XD"]
            } =>
                new(target, "gd32f30x", 0x2ba01477, 0x1ffff7e0,
                    "studiox_match [expr {[studiox_read 0x4002201c] & 3}] 0 OptionProtection"),
            { Series: "GD32F30x", Core: "cortex-m4", Fpu: "fpv4-sp-d16", FlashKiB: not 1024 } =>
                new(target, "gd32f30x", 0x2ba01477, 0x1ffff7e0, ""),
            // GD32C2x1 Rev 1.1 §1.7.1、§2.4.6。C211 使用另一驱动。
            { Series: "GD32C2x1", Core: "cortex-m23", Fpu: null, Symbols: ["GD32C221" or "GD32C231"] } =>
                new(target, "gd32c221_231", 0x0bf11477, 0x1fff0be0,
                    "studiox_match [expr {[studiox_read 0x40022020] & 0xff}] 0xa5 SPC"),
            // GD32E53x Rev 1.0 §1.6.1、§2.4.11。密度寄存器与 F50x 同址，但 SPC 编码和位置均不同。
            { Series: "GD32E53x", Core: "cortex-m33", Fpu: "fpv5-sp-d16", Symbols: ["GD32E53X", "GD32E535"] } =>
                new(target, "gd32e53x", 0x0be12477, 0x1ffff7e0,
                    "studiox_match [expr {[studiox_read 0x40022028] & 0xff}] 0xa5 SPC"),
            // GD32F50x Rev 1.4 §1.6.1、§6.4.6、§6.4.10。同时检查已生效的两级保护状态。
            { Series: "GD32F50x", Core: "cortex-m33", Fpu: "fpv5-sp-d16", Symbols: ["GD32F50X", "GD32F502" or "GD32F503" or "GD32F505"] } =>
                new(target, "gd32f50x", 0x0be12477, 0x1ffff7e0, """
                    studiox_match [expr {([studiox_read 0x40022018] >> 8) & 0xff}] 0xaa SPC
                    studiox_match [expr {[studiox_read 0x40022040] & 3}] 0 Protection
                    """),
            { Series: "GD32F527" } => F527(target),
            // GD32EB 1.5.13 的 G533、G553 条目均指定 gd32g5x3。共用启动汇编从 0x1fffb3e0 高半字读取 SRAM，
            // gd32g5x3_fmc.h 的 MAIN_FLASH_SIZE 取低半字，保护和双区字段使用同一片内 Flash 控制器定义。
            // 双区要求选项和当前映射均为 bank0 在前。仅只读检查，绝不代改时钟或选项字节。
            { Series: "GD32G5x3", Core: "cortex-m33", Fpu: "fpv5-sp-d16", Startup: "startup_gd32g5x3.S" }
                when target is { Symbols: ["GD32G533"], FlashKiB: 256, RamKiB: 64 } or
                { Symbols: ["GD32G553"], FlashKiB: 512, RamKiB: 128 } =>
                new(target, "gd32g5x3", 0x0be12477, 0x1fffb3e0, """
                    set option [studiox_read 0x40022020]
                    studiox_match [expr {$option & 0xff}] 0xaa SPC
                    if {$option & (1 << 22)} {
                        studiox_match [expr {($option >> 20) & 1}] 0 BootBank
                        studiox_match [expr {($option >> 15) & 1}] 1 OptionSwap
                        studiox_match [expr {([studiox_read 0x40010000] >> 8) & 1}] 1 FlashSwap
                    }
                    """),
            _ => null
        };
    }

    internal bool RequiresBinding => Target is { Series: "GD32F30x", FlashKiB: 1024 };

    internal string Core => Target.Core switch
    {
        "cortex-m23" => "Cortex-M23",
        "cortex-m33" => "Cortex-M33",
        _ => "Cortex-M4"
    };

    internal uint Part => Target.Core switch
    {
        "cortex-m23" => 0xd20,
        "cortex-m33" => 0xd21,
        _ => 0xc24
    };

    internal bool MatchesCpu(IReadOnlyList<string> flags) =>
        flags.SequenceEqual(["-mcpu=" + Target.Core, "-mthumb"]) ||
        flags.SequenceEqual(["-mcpu=" + Target.Core, "-mthumb", "-mfloat-abi=soft"]) ||
        Target.Fpu is { } mdkFpu && flags.SequenceEqual(["-mcpu=" + Target.Core, "-mthumb", "-mfpu=" + mdkFpu, "-mfloat-abi=hard"]) ||
        Target.Fpu is { } fpu && flags.SequenceEqual(["-mcpu=" + Target.Core, "-mthumb", "-mfloat-abi=hard", "-mfpu=" + fpu]) ||
        Target.Series == "GD32F527" && flags.SequenceEqual(["-mcpu=cortex-m33", "-mthumb", "-mfloat-abi=hard", "-mfpu=fpv4-sp-d16"]);

    internal string Setup => FormattableString.Invariant($$"""
        source [find target/swj-dp.tcl]
        swj_newdap {{Driver}} cpu -irlen 4 -ircapture 0x1 -irmask 0xf -expected-id 0x{{Tap:x8}}
        dap create {{Driver}}.dap -chain-position {{Driver}}.cpu
        set _TARGETNAME {{Driver}}.cpu
        target create $_TARGETNAME cortex_m -endian little -dap {{Driver}}.dap
        $_TARGETNAME configure -work-area-phys 0x20000000 -work-area-size 0x1000 -work-area-backup 0
        flash bank {{Driver}}.flash {{Driver}} 0x08000000 0 0 0 $_TARGETNAME
        adapter srst delay 100
        reset_config srst_nogate
        cortex_m reset_config sysresetreq
        """);

    internal string Identity => Target.Series == "GD32F527" ? F527Identity : FormattableString.Invariant($$"""
        set density [studiox_read 0x{{Density:x8}}]
        studiox_match [expr {$density & 0xffff}] {{Target.FlashKiB}} FlashKiB
        studiox_match [expr {($density >> 16) & 0xffff}] {{Target.RamKiB}} RamKiB
        {{Checks}}
        """);
}
