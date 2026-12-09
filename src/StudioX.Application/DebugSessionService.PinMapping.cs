namespace StudioX.Application;

using StudioX.Engine;
using StudioX.Engine.Debugging;

public sealed partial class DebugSessionService
{
    private static string PinMappingVerifyCommand(string project, DownloadImageSnapshot image)
    {
        // OpenOCD 从工程工作目录读取本次校验过的逻辑快照。
        var path = Path.GetRelativePath(project, image.Path).Replace('\\', '/');
        var quoted = "\"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$")
            .Replace("[", "\\[").Replace("]", "\\]") + "\"";
        return "-interpreter-exec console " + MiRecord.Quote($"monitor verify_image {quoted} 0x{image.Preview.Address:x8} bin");
    }
}
