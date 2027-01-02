namespace StudioX.Engine;

/// <summary>Work Bench 和器件包中均有共用 PID 的芯片。在驱动探测前只读核对，不尝试解除读保护。</summary>
internal static class VendorAtHardware
{
    internal static string Identity(string device, uint pid, bool fpu)
    {
        var check = FormattableString.Invariant($"studiox_match [studiox_read 0xe0042000] 0x{pid:x8} PID");
        // 各系列 RM 的器件电子签名表：UID[95:88] 是系列号。只比较这一字节，不绑定单板。
        var series = device.ToUpperInvariant() switch
        {
            // AT32A403AVCT7 与 AT32F403ACCT7 的 Work Bench PID 同为 0x70050242。
            var id when id.StartsWith("AT32F403A", StringComparison.Ordinal) => 0x07,
            var id when id.StartsWith("AT32F413", StringComparison.Ordinal) => 0x04,
            var id when id.StartsWith("AT32F415", StringComparison.Ordinal) => 0x05,
            var id when id.StartsWith("AT32F423", StringComparison.Ordinal) => 0x12,
            var id when id.StartsWith("AT32A423", StringComparison.Ordinal) => 0x1d,
            _ => 0
        };
        if (series != 0)

        {
            check += FormattableString.Invariant($"\nstudiox_match [expr {{([studiox_read 0x1ffff7f0] >> 24) & 0xff}}] 0x{series:x2} UID_SERIES");
        }

        // artery_probe 用 FPU 选择同 PID 的 F413 或 F415 闪存保护块布局。
        // 同 Cortex-M 驱动一样读取 MVFR0 的单/双精度能力，禁止靠写 CPACR 试探。
        if (pid is 0x700301c5 or 0x70030240 or 0x70030242)

        {
            check += FormattableString.Invariant($"\nstudiox_match [expr {{[studiox_read 0xe000ef40] & 0xff0}}] 0x{(fpu ? 0x20 : 0):x2} MVFR0");
        }
        return check;
    }
}
