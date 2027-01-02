namespace StudioX.Engine;

internal sealed partial record VendorGdHardware
{
    // GD32F527xx Rev 1.5 表 1-1、§1.7.1。工厂 SRAM_DENSITY 含 0x10000000 的独立 TCM。
    // GD32EB 的 startup_gd32f527.S 先初始化这 64 KiB，再从低半字减 64 清零主 SRAM。
    private static VendorGdHardware? F527(VendorGdTarget target) =>
        target is { Core: "cortex-m33", Fpu: "fpv5-sp-d16", Symbols: ["GD32F527"], Startup: "startup_gd32f527.S" } &&
        (target.FlashKiB, target.RamKiB) is (4096, 1088) or (7680, 576)
            ? new(target, "gd32f527", 0x0be12477, 0x1fff7a20, "")
            : null;

    // §1.6.1、§3.3.14-15、§3.4.5-6、§3.4.17。交换区只影响映射，不改变擦除地址。
    // 验证硬件复位后加载的保护、启动和映射状态。只读 EFUSE_CTL 镜像，不发起熔丝操作。
    // 厂商 openocd_gdlink.cfg 将物理两区（含扩展区）作为单个自动探测的逻辑 Flash bank。
    private string F527Identity => FormattableString.Invariant($$"""
        set density [studiox_read 0x{{Density:x8}}]
        studiox_match [expr {($density >> 16) & 0xffff}] {{Target.FlashKiB}} FlashKiB
        studiox_match [expr {$density & 0xffff}] {{Target.RamKiB}} RamKiB
        set option [studiox_read 0x40023c14]
        studiox_match [expr {($option >> 8) & 0xff}] 0xaa SPC
        studiox_match [expr {($option >> 31) & 1}] 0 ReadProtection
        studiox_match [expr {($option >> 16) & 0xfff}] 0xfff SectorProtection0
        studiox_match [expr {[studiox_read 0x40023c18] & 0x0fffffff}] 0x0fffffff SectorProtection1
        studiox_match [expr {[studiox_read 0x40023e08] & 0xb}] 0 FuseProtection
        studiox_match [expr {($option >> 4) & 1}] 0 BootBank
        studiox_match [expr {([studiox_read 0x40013800] >> 8) & 1}] 0 FlashSwap
        """);
}
