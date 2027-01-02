namespace StudioX.Engine;

using System.Runtime.Versioning;
using StudioX.Foundation;

/// <summary>IDE 直接调用的 size 和 objcopy 仅需读取选中的 ELF，无需访问源码、构建树或网络。</summary>
internal sealed class OfflineBinutils(ResolvedToolset tools, string build, IReadOnlyDictionary<string, string> environment,
    IProgress<string>? output)
{
    internal Task<ProcessResult> SizeAsync(IReadOnlyList<string> images, string directory, CancellationToken token)
        => RunAsync(images, directory, null, null, token);

    internal Task<ProcessResult> ConvertAsync(string image, string artifact, string format, CancellationToken token)
        => RunAsync([image], build, artifact, format, token);

    private async Task<ProcessResult> RunAsync(IReadOnlyList<string> images, string directory, string? artifact,
        string? format, CancellationToken token)
    {
        var executable = tools.Tool(artifact is null ? "size" : "objcopy");
        var timeout = TimeSpan.FromSeconds(artifact is null ? 20 : 30);
        // 导入工程沿用 ./ 前缀，避免以 - 或 @ 开头的目标名成为选项或响应文件。
        string Display(string path) => directory == build ? "./" + Path.GetRelativePath(build, path).Replace('\\', '/') : path;
        if (!OperatingSystem.IsWindows())
        {
            string[] arguments = artifact is null ? images.Select(Display).ToArray()
                : ["-O", format!, Display(images[0]), Display(artifact)];
            return await new ProcessRunner().RunAsync(new(executable, arguments, directory, timeout, environment,
                RemoveEnvironment: ToolsetEnvironment.AmbientVariables, Output: output)
            {
                WriteDirectories = artifact is null ? [] : [build]
            }, token);
        }

        token.ThrowIfCancellationRequested();
        using var lease = ToolUsageLease.ForExecutable(executable);
        using var work = new ToolWorkspace();
        var staged = await OfflineToolFiles.StageAsync(work, tools, executable, token);
        // Win32 Binutils 以本机代码页读取参数。只给出临时区内的 ASCII 相对路径，输入目录不可写。
        var prefix = Path.GetFileName(work.DirectoryPath);
        var inputs = new string[images.Count];
        for (var i = 0; i < inputs.Length; i++)
        {
            inputs[i] = $"{prefix}-{i}.elf";
            await CopyAsync(BuildFile(images[i]), Path.Combine(work.DirectoryPath, inputs[i]), token);
        }
        var converted = "run/" + prefix + ".out";
        if (artifact is not null)
        {
            Directory.CreateDirectory(Path.Combine(work.DirectoryPath, "run"));
        }
        var result = await WindowsOfflineTool.RunAsync(work, new(staged,
            artifact is null ? inputs : ["-O", format!, inputs[0], converted], work.DirectoryPath, timeout), token);

        // 短命令退出后一次性还原路径，管道分块边界可能恰好落在文件名中间。
        string Restore(string text)
        {
            if (text.Length == 0)
            {
                return text;
            }
            text = text.Replace(staged, executable, StringComparison.OrdinalIgnoreCase);
            for (var i = 0; i < inputs.Length; i++)

            {
                text = text.Replace(inputs[i], Display(images[i]), StringComparison.Ordinal);
            }
            if (artifact is not null)
            {
                text = text.Replace(converted, Display(artifact), StringComparison.Ordinal);
            }
            output?.Report(text);
            return text;
        }
        result = result with
        {
            StandardOutput = Restore(result.StandardOutput),
            StandardError = Restore(result.StandardError)
        };
        if (result.Success && artifact is not null)
        {
            // 从租约目录重新核对路径。临时文件与最终产物位于同一卷，取消或复制失败时保留原文件。
            var source = PathBoundary.Resolve(Path.GetDirectoryName(work.DirectoryPath)!,
                Path.GetFileName(work.DirectoryPath) + "/" + converted);
            var temporary = BuildFile(artifact) + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await CopyAsync(source, temporary, token, artifact);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, BuildFile(artifact), overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
        }
        return result;
    }

    private string BuildFile(string path) => PathBoundary.Resolve(Path.GetDirectoryName(build)!,
        Path.GetFileName(build) + "/" + Path.GetRelativePath(build, path).Replace('\\', '/'));

    [SupportedOSPlatform("windows")]
    private static async Task CopyAsync(string source, string destination, CancellationToken token, string? artifact = null)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        WindowsFileIdentity.RequireSingleLink(input.SafeFileHandle, source);
        if (artifact is not null && input.Length == 0)

        {
            throw new StudioXException("BUILD_ARTIFACT", "转换后的固件文件为空：" + artifact);
        }
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, true);
        await input.CopyToAsync(target, token);
    }
}
