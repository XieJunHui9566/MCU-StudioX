namespace StudioX.Engine.Hdl;

using System.Runtime.Versioning;
using StudioX.Foundation;

/// <summary>为单次 Yosys 调用准备私有副本，仅从已退出的隔离进程取回指定产物。</summary>
[SupportedOSPlatform("windows")]
internal static class YosysStaging
{
    internal static IEnumerable<string> MappingInputs(string root, CancellationToken token)
    {
        // af_map.tcl 还会查找当前目录的库和 pre/post_map.asf。只跳过原生构建区顶层的历史布局，
        // 不遍历这些数据库，也不按名称过滤 source、includes 或其他输入子树中的文件。
        var directory = new DirectoryInfo(root);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)

        {
            throw new StudioXException("PATH_LINK", "综合输入目录不能是链接：" + root);
        }
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)

            {
                throw new StudioXException("PATH_LINK", "综合输入不能包含链接：" + entry.FullName);
            }
            if (entry is FileInfo)
            {
                yield return entry.Name;
                continue;
            }
            if (entry.Name is "alta_db" or "original-route" or "counter-route" or "first-improvement" or "second-improvement"
                or "first-route" or "second-route" or "third-route" or "fourth-route" or "fifth-route"
                or "rejected-increment" or "rejected-logic" or "rejected-layout" or "rejected-route")

            {
                continue;
            }
            foreach (var file in ToolsetSnapshot.Capture(entry.FullName, token).Files)

            {
                yield return entry.Name + "/" + file;
            }
        }
    }

    internal static Task CopyVerifiedAsync(string source, string destination, string? expected, CancellationToken token) =>
        OfflineToolFiles.CopyVerifiedAsync(source, destination, expected, token, "HDL_TOOL_HASH");

    internal static async Task<bool> CopyOutputAsync(ToolWorkspace workspace, string snapshot, string relative,
        bool required, CancellationToken token)
    {
        // 容器有会话目录的修改权。从租约所在的父目录开始复核，并保持同一个只读句柄直到复制完成。
        var sessions = Path.GetDirectoryName(workspace.DirectoryPath)!;
        var source = PathBoundary.Resolve(sessions, Path.GetFileName(workspace.DirectoryPath) + "/run/" + relative);
        if (!File.Exists(source))
        {
            return false;
        }
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        WindowsFileIdentity.RequireSingleLink(input.SafeFileHandle, source);
        if (required && input.Length == 0)
        {
            return false;
        }
        var target = PathBoundary.Resolve(snapshot, relative);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, true);
        await input.CopyToAsync(output, token);
        return true;
    }
}
