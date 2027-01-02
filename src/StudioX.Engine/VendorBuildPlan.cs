namespace StudioX.Engine;

internal sealed record VendorTcmLayout(uint MainKiB, uint TcmOrigin, uint TcmKiB, string Region, bool ContiguousAlias);

internal sealed record VendorBuildPlan(string EntryFile, string LinkerScript, string[] Sources, string[] IncludeDirectories,
    string[] Defines, string[] CpuFlags, uint FlashOrigin, uint FlashBytes, uint RamOrigin, uint RamBytes,
    string Standard = "gnu11", string Optimization = "-O0")
{
    internal VendorTcmLayout? TcmLayout
    {
        get; init;
    }
    internal string? PrivateLinkerScript
    {
        get; init;
    }
    internal LegacyMdkRuntime? Mdk
    {
        get; init;
    }
    internal ArmCMakeTarget? CMakeTarget
    {
        get; init;
    }
    // 厂商的 MDK 导出有时已配套提供 GNU 启动文件和链接脚本，无需转换 ARMASM。
    internal string? GccStartup
    {
        get; init;
    }
    internal string? Startup => Mdk?.OriginalStartup ?? GccStartup ?? CMakeTarget?.Startup;
    internal bool ExportCMake => Mdk != null || GccStartup != null;
    internal static bool IsCpp(string file) => Path.GetExtension(file) is ".cpp" or ".cc" or ".cxx";
    internal bool UsesCpp => Sources.Any(IsCpp);
}
