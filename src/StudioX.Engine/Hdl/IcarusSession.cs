namespace StudioX.Engine.Hdl;

using StudioX.Foundation;

/// <summary>一次前端分析，或一次 testbench 编译和执行。两阶段只共享本次私有工具和快照。</summary>
internal sealed class IcarusSession(ResolvedToolset tools, string snapshot) : IDisposable
{
    private ToolWorkspace? workspace;

    // Windows 驱动通过命令解释器启动 ivlpp/ivl。使用无空格的相对路径，VVP 内嵌的模块路径也保持相对。
    internal string Library => OperatingSystem.IsWindows()
        ? Path.Combine("..", "tool", Path.GetRelativePath(tools.RootDirectory, tools.ResourceDirectory("ivl")))
        : IcarusToolPath.ForLibraryDirectory(tools.ResourceDirectory("ivl"));

    internal async Task<ProcessResult> RunAsync(string role, ProcessRequest request, string artifact, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())

        {
            return await new ProcessRunner().RunAsync(request, token);
        }

        using var lease = ToolUsageLease.ForExecutable(request.Executable);
        workspace ??= new ToolWorkspace();
        var binaries = Path.Combine(workspace.DirectoryPath, "tool");
        var run = Path.Combine(workspace.DirectoryPath, "run");
        if (role == "iverilog")
        {
            Directory.CreateDirectory(binaries);
            var editor = artifact == "includes.txt";
            var backend = editor ? "null" : "vvp";
            var driver = tools.Manifest.Executables["iverilog"];
            foreach (var (relative, hash) in tools.Manifest.Sha256)
            {
                token.ThrowIfCancellationRequested();
                // 内置 Windows 驱动只依赖系统库。实时检查无需 VVP 及其 bin 目录中的动态库。
                // ivl 和 VPI 的运行库位于 lib/ivl，两个后端都保留。
                if (editor && relative != driver && Path.GetDirectoryName(relative) == Path.GetDirectoryName(driver))
                {
                    continue;
                }
                if (Path.GetExtension(relative) is ".tgt" or ".conf")
                {
                    var name = Path.GetFileNameWithoutExtension(relative);
                    if (name != backend && name != backend + "-s")
                    {
                        continue;
                    }
                }
                var target = PathBoundary.Resolve(binaries, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await YosysStaging.CopyVerifiedAsync(PathBoundary.Resolve(tools.RootDirectory, relative), target, hash, token);
            }
            Directory.CreateDirectory(run);
            foreach (var file in ToolsetSnapshot.Capture(snapshot, token).Files)
            {
                token.ThrowIfCancellationRequested();
                if (!editor && file != "capture.v" && !file.StartsWith("source/", StringComparison.Ordinal))
                {
                    continue;
                }
                var target = PathBoundary.Resolve(run, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var input = new FileStream(PathBoundary.Resolve(snapshot, file), FileMode.Open, FileAccess.Read,
                    FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                WindowsFileIdentity.RequireSingleLink(input.SafeFileHandle, file);
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, true);
                await input.CopyToAsync(output, token);
            }
        }

        // VVP 还会解析自身可执行路径。由父进程先取短路径以兼容较深的中文暂存目录。
        var result = await WindowsOfflineTool.RunAsync(workspace, request with
        {
            Executable = PathBoundary.Resolve(binaries, tools.Manifest.Executables[role]),
            WorkingDirectory = run,
            Environment = null,
            WriteDirectories = null
        }, token, useShortPaths: true);
        // 日志由父进程实时写入。只取回预定产物，不发布 testbench 创建的其他文件。
        if (result.Success)
        {
            var required = artifact == "simulation.vvp";
            if (!await YosysStaging.CopyOutputAsync(workspace, snapshot, artifact, required, token) && required)

            {
                throw new StudioXException("HDL_SIM_FAILED", "testbench 编译未生成有效的仿真文件。");
            }
        }
        return result;
    }

    public void Dispose() => workspace?.Dispose();
}
