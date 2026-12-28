namespace StudioX.Engine;

using StudioX.Packages;
public sealed record DownloadConfiguration(DeviceDefinition Device, OpenOcdDefinition OpenOcd, DownloadOptions Options, string? TargetScriptText = null)
{
    private bool IsCubeMx => OpenOcd.TargetScript == "" && TargetScriptText is not null && Device.ToolsetId == CubeMxImportService.ToolsetId;

    // 工程中的同名 target/ 脚本不能遮蔽随附脚本。未单独暂存映像时由进程服务分配私有工作目录。
    internal string OpenOcdWorkingDirectory(string project) => IsCubeMx ? "" : project;

    // Windows OpenOCD 的命令行和 GDB monitor 使用不同的路径编码，统一在私有目录中读取 ASCII 文件名。
    internal bool RequiresPrivateImageDirectory(string imageAbsolutePath) => IsCubeMx && imageAbsolutePath.Any(c => !char.IsAscii(c));
}
