namespace StudioX.Engine;

using System.Security.Cryptography;
using StudioX.Foundation;

/// <summary>组件诊断、工程健康检查共用的只读版本探测。工作目录始终为私有目录。</summary>
public static class ToolVersionProbe
{
    /// <summary>在各自的私有工作区中并行查询版本；诊断始终按请求顺序返回。</summary>
    public static async Task<IReadOnlyList<(string Role, ProcessResult Result)>> RunBatchAsync(
        ResolvedToolset tools, IEnumerable<string> roles, TimeSpan timeout, CancellationToken token,
        Action<string>? starting = null)
    {
        var names = roles.ToArray();
        var results = new (string, ProcessResult)[names.Length];
        var gate = new Lock();
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = BuildParallelism.ComponentWorkers };
        await Parallel.ForAsync(0, names.Length, options, async (index, stop) =>
        {
            var role = names[index];
            if (starting is not null)
            {
                lock (gate)
                {
                    starting(role);
                }
            }
            results[index] = (role, await RunAsync(tools, role, timeout, stop));
        });
        return results;
    }

    public static async Task<ProcessResult> RunAsync(ResolvedToolset tools, string role, TimeSpan timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var executable = tools.Tool(role);
        string[] arguments = role.StartsWith("gdb", StringComparison.Ordinal) ? ["--nx", "--nh", "--version"] : ["--version"];
        // Git for Windows 启动时要读写 /dev/null，沿用低完整性探测。
        if (OperatingSystem.IsWindows() && role != "git")
        {
            // 探测不需要设备或工程访问权。即使探测失败，也不提高权限重试。
            using var lease = ToolUsageLease.ForExecutable(executable);
            // 固定基址的程序无法在容器中装载（Win32 623）。其启动器还可能依赖原发行树。
            // 持有同一只读句柄，校验通过后才能按低完整性启动，不能用替换的头部改变权限。
            await using var image = File.OpenRead(executable);
            if (OfflineToolFiles.RequiresFixedBase(image))
            {
                image.Position = 0;
                var hash = await SHA256.HashDataAsync(image, token).ConfigureAwait(false);
                if (!tools.Manifest.Sha256.TryGetValue(tools.Manifest.Executables[role], out var expected) ||
                    !Convert.ToHexString(hash).Equals(expected, StringComparison.OrdinalIgnoreCase))

                {
                    throw new StudioXException("TOOL_HASH", "版本探测程序与清单不一致：" + role);
                }
                return await ProbeRestrictedAsync().ConfigureAwait(false);
            }
            using var work = new ToolWorkspace();
            var copy = await OfflineToolFiles.StageAsync(work, tools, executable, token).ConfigureAwait(false);
            if (role.StartsWith("gdb", StringComparison.Ordinal))

            {
                await OfflineToolFiles.StagePythonLibraryAsync(work, tools, executable, token).ConfigureAwait(false);
            }
            var request = new ProcessRequest(copy, arguments, work.DirectoryPath, timeout);
            return await WindowsOfflineTool.RunAsync(work, request, token).ConfigureAwait(false);
        }
        return await ProbeRestrictedAsync().ConfigureAwait(false);

        Task<ProcessResult> ProbeRestrictedAsync()
        {
            var environment = ToolsetEnvironment.Create(tools);
            if (role == "python" && tools.Manifest.ResourceDirectories?.ContainsKey("python-env") == true)

            {
                environment["PYTHONHOME"] = tools.ResourceDirectory("python-env");
            }
            return new ProcessRunner().RunAsync(new(executable, arguments, "", timeout, environment)
            {
                WriteDirectories = []
            }, token);
        }
    }
}
