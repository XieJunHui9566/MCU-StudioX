namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

/// <summary>Windows Ninja 用本机代码页读取 GCC 的 UTF-8 依赖路径。用固定私有副本避免配置失败和每次全量重编。</summary>
internal sealed class CubeMxBuildWorkspace : IDisposable
{
    private readonly string root;
    private readonly ToolUsageLease lease;
    internal string DirectoryPath
    {
        get;
    }

    private CubeMxBuildWorkspace(string original, string directory, ToolUsageLease exclusive)
    {
        root = original;
        DirectoryPath = directory;
        lease = exclusive;
    }

    internal static bool RequiresMirror(string path) => OperatingSystem.IsWindows() && !Ascii.IsValid(path);

    internal static async Task<CubeMxBuildWorkspace> CreateAsync(string? data, string root, string stamp,
        IProgress<string>? progress, CancellationToken token)
    {
        progress?.Report("正在准备 CubeMX 兼容构建目录…");
        data ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCUStudioX");
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())))[..24];
        // 保留空格，使 CMake 在编译数据库中为路径加引号，映回含空格的工程目录后参数仍然有效。
        var parent = PathBoundary.Resolve(data, $"cubemx/{key}");
        var directory = PathBoundary.Resolve(parent, "project files");
        if (directory.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, HostPlatform.PathComparison))

        {
            throw new StudioXException("CUBEMX_WORKSPACE", "兼容构建目录不能位于工程内。");
        }
        Directory.CreateDirectory(directory);
        if (RequiresMirror(parent))
        {
            var encoding = CodePagesEncodingProvider.Instance.GetEncoding(0);
            if (encoding is null || encoding.GetString(encoding.GetBytes(parent)) != parent)

            {
                directory = Path.Combine(WindowsToolPath.Compatible(parent), "project files");
            }
        }
        var workspace = new CubeMxBuildWorkspace(root, directory, ToolUsageLease.Acquire(directory, maintenance: true));
        try
        {
            await workspace.SyncAsync(stamp, token);
            return workspace;
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    private static IEnumerable<string> Inputs(string path, CancellationToken token)
    {
        foreach (var relative in ProjectSourceSnapshot.Files(path, token: token))
        {
            if (!relative.StartsWith("build/", StringComparison.OrdinalIgnoreCase) &&
                !relative.StartsWith("cmake-build-", StringComparison.OrdinalIgnoreCase))

            {
                yield return relative;
            }
        }
        foreach (var metadata in new[] { ".studiox/project.json", ProjectBuildSettings.RelativePath, DevelopmentComponentLock.RelativePath })
        {
            if (File.Exists(PathBoundary.Resolve(path, metadata)))
            {
                yield return metadata;
            }
        }
    }

    private async Task SyncAsync(string stamp, CancellationToken token)
    {
        // 内容签名也包括文件名大小写。旧文件和空父目录先退场，使大小写改名及目录改文件都能同步。
        var inputs = Inputs(root, token).ToHashSet(StringComparer.Ordinal);
        foreach (var old in Inputs(DirectoryPath, token).Where(path => !inputs.Contains(path)).ToArray())
        {
            var obsolete = PathBoundary.Resolve(DirectoryPath, old);
            File.Delete(obsolete);
            var parent = Path.GetDirectoryName(obsolete)!;
            while (!HostPlatform.PathComparer.Equals(parent, DirectoryPath) && !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent);
                parent = Path.GetDirectoryName(parent)!;
            }
        }
        foreach (var relative in inputs)

        {
            await CopyChangedAsync(root, DirectoryPath, relative, token);
        }

        if (stamp != await DebugSourceStamp.ComputeAsync(DirectoryPath, token) ||
            stamp != await DebugSourceStamp.ComputeAsync(root, token))

        {
            throw new StudioXException("CUBEMX_CHANGED", "准备兼容构建目录时工程输入发生变化，请重新编译。");
        }
        var build = PathBoundary.Resolve(root, ".build");
        Directory.CreateDirectory(build);
        var identity = PathBoundary.Resolve(DirectoryPath, ".build/studiox-runtime.json");
        if (File.Exists(identity) && !File.Exists(PathBoundary.Resolve(build, "compile_commands.json")))

        {
            File.Delete(identity);
        }
    }

    private static async Task CopyChangedAsync(string source, string destination, string relative, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var input = PathBoundary.Resolve(source, relative);
        var target = PathBoundary.Resolve(destination, relative);
        await using var read = File.OpenRead(input);
        if (File.Exists(target) && read.Length == new FileInfo(target).Length)
        {
            await using var current = File.OpenRead(target);
            var hash = await SHA256.HashDataAsync(read, token);
            var previous = await SHA256.HashDataAsync(current, token);
            if (hash.AsSpan().SequenceEqual(previous))
            {
                return;
            }
            read.Position = 0;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var write = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))

            {
                await read.CopyToAsync(write, token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    internal string Display(string text) => text
        .Replace(DirectoryPath.Replace('\\', '/'), root.Replace('\\', '/'), HostPlatform.PathComparison)
        .Replace(DirectoryPath, root, HostPlatform.PathComparison);

    internal IProgress<string> MapOutput(IProgress<string> target) => new MappedOutput(this, target);

    private sealed class MappedOutput(CubeMxBuildWorkspace workspace, IProgress<string> target) : IProgress<string>
    {
        public void Report(string value) => target.Report(workspace.Display(value));
    }

    private string RelativeArtifact(string path) =>
        Path.GetRelativePath(Path.Combine(DirectoryPath, ".build"), path).Replace('\\', '/');

    internal string OriginalArtifact(string path) => PathBoundary.Resolve(root, ".build/" + RelativeArtifact(path));

    internal async Task<bool> TryPublishAsync(string[] artifacts, string stamp, ProjectManifest project, CancellationToken token)
    {
        if (stamp != await DebugSourceStamp.ComputeAsync(DirectoryPath, token) ||
            stamp != await DebugSourceStamp.ComputeAsync(root, token) ||
            project != await ProjectService.ReadAsync(root, token))

        {
            return false;
        }
        // clangd 和导航必须指向用户编辑的文件。只转换 JSON 字符串值，不对转义后的命令行做文本替换。
        const string database = ".build/compile_commands.json";
        await using var stream = File.OpenRead(PathBoundary.Resolve(DirectoryPath, database));
        var commands = (await JsonNode.ParseAsync(stream, cancellationToken: token))!.AsArray();
        foreach (var command in commands)
        {
            token.ThrowIfCancellationRequested();
            foreach (var key in new[] { "file", "directory", "command", "output" })

            {
                if (command![key] is JsonValue value)
                {
                    command[key] = Display(value.GetValue<string>());
                }
            }
        }
        await JsonStore.WriteAsync(PathBoundary.Resolve(root, database), commands, token);
        // 整个英文工程迁移到中文路径时，旧原地配置仍指向搬迁前的目录，会让 clangd 拒绝新数据库。
        // 与 --fresh 一样只失效 CMake 生成的缓存和 IDE 标识，保留用户固件、下载记录和日志。
        var previous = PathBoundary.Resolve(root, ".build/studiox-runtime.json");
        if (File.Exists(previous))
        {
            File.Delete(PathBoundary.Resolve(root, ".build/CMakeCache.txt"));
            File.Delete(previous);
        }
        foreach (var path in artifacts)

        {
            await CopyChangedAsync(DirectoryPath, root, ".build/" + RelativeArtifact(path), token);
        }
        return true;
    }

    public void Dispose() => lease.Dispose();
}
