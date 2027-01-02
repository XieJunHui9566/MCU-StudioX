namespace StudioX.Engine;

using StudioX.Packages;
public sealed record DownloadConfiguration(DeviceDefinition Device, OpenOcdDefinition OpenOcd, DownloadOptions Options, string? TargetScriptText = null)
{
    internal VendorOpenOcd? VendorDriver
    {
        get; init;
    }
    internal bool IsPy32Pack
    {
        get; init;
    }
    internal bool MappedMdkSources
    {
        get; init;
    }
    internal LegacyMdkPartition? Partition
    {
        get; init;
    }
    internal LegacyMdkRamPool[] RamPools { get; init; } = [];
    internal DeviceDefinition ImageDevice => Partition is not { } range ? Device :
        IsPy32Pack ? range.ForImage(Device) with
        {
            OpenOcd = OpenOcd with
            {
                ApplicationFlashBytes = range.Bytes
            }
        } :
        range.ForImage(Device);
    public string? PartitionDescription => RamPools.Length == 0 ? Partition?.Description(Device.FlashOrigin) :
        (Partition?.Description(Device.FlashOrigin) ?? "") +
        "目标声明了独立内存池 " + string.Join("、", RamPools.Select(p => $"0x{p.Origin:X8}")) +
        "。仅允许无装载数据的预留区，请核对板载 RAM 容量和初始化顺序。";
    public bool RequiresBoardBinding => IsPy32Pack || VendorDriver?.IsPy32 == true ||
        VendorDriver?.IsGd32 == true && VendorGdHardware.Find(Device.Id)?.RequiresBinding == true;
    public string? BoundBoard => Options.BoardFingerprint?[..12];
    public string? BoundBoardModel
    {
        get; internal init;
    }
    // 绑定后 Device.Id 可能已换成实物料号。换板时仍按工程原来的容量组或 MDK 目标选择。
    public IReadOnlyList<string> BoardModels => RequiresBoardBinding
        ? VendorBoardBinding.ModelsFor(BoardBinding?.ProjectDevice ?? Device.Id) : [];
    public bool NeedsBoardBinding => RequiresBoardBinding && BoundBoard is null;
    internal VendorBoardBinding? BoardBinding
    {
        get; init;
    }
    internal string OpenOcdExecutable(ResolvedToolset tools) => VendorDriver?.Executable ?? tools.Tool("openocd");
    private bool UsesEmbeddedArmScript => OpenOcd.TargetScript == "" && TargetScriptText is not null && Device.ToolsetId == CubeMxImportService.ToolsetId;

    // 工程中的同名 target/ 脚本不能遮蔽随附脚本。未单独暂存映像时由进程服务分配私有工作目录。
    internal string OpenOcdWorkingDirectory(string project) => UsesEmbeddedArmScript ? "" : project;

    // Windows OpenOCD 的命令行和 GDB monitor 使用不同的路径编码，统一在私有目录中读取 ASCII 文件名。
    internal bool RequiresPrivateImageDirectory(string imageAbsolutePath) =>
        RequiresBoardBinding || UsesEmbeddedArmScript && imageAbsolutePath.Any(c => !char.IsAscii(c));
}
