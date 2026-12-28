namespace StudioX.Engine;

using System.Security.Cryptography;
using StudioX.Foundation;

/// <summary>组件诊断、工程健康检查共用的只读版本探测。工作目录始终为私有目录。</summary>
public static class ToolVersionProbe
{
    public static async Task<ProcessResult> RunAsync(ResolvedToolset tools, string role, TimeSpan timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var executable = tools.Tool(role);
        if (OperatingSystem.IsWindows() && role is "ninja" or "sdcc")
        {
            // 单文件版本探测无需工程或其它 SDK 目录。只授予私有副本访问权，失败时不降级重试。
            using var lease = ToolUsageLease.ForExecutable(executable);
            using var work = new ToolWorkspace();
            var copy = PathBoundary.Resolve(work.DirectoryPath, Path.GetFileName(executable));
            File.Copy(executable, copy);
            using var stream = File.OpenRead(copy);
            var hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
            if (!tools.Manifest.Sha256.TryGetValue(tools.Manifest.Executables[role], out var expected)
                || !Convert.ToHexString(hash).Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new StudioXException("TOOL_HASH", $"版本探测副本校验失败：{role}。");
            }
            return await WindowsOfflineTool.RunAsync(work, new(copy, ["--version"], work.DirectoryPath, timeout), token)
                .ConfigureAwait(false);
        }
        var environment = ToolsetEnvironment.Create(tools);
        if (role == "python" && tools.Manifest.ResourceDirectories?.ContainsKey("python-env") == true)
        {
            environment["PYTHONHOME"] = tools.ResourceDirectory("python-env");
        }
        string[] arguments = role.StartsWith("gdb", StringComparison.Ordinal) ? ["--nx", "--nh", "--version"] : ["--version"];
        return await new ProcessRunner().RunAsync(new(executable, arguments, "", timeout, environment)
        {
            WriteDirectories = []
        }, token)
            .ConfigureAwait(false);
    }
}
