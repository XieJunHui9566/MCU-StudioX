namespace StudioX.Engine;

using System.Security.Cryptography;
using StudioX.Foundation;

/// <summary>独立构建后端的工程输入快照；排除 IDE/Git 目录并拒绝链接。</summary>
internal static class ProjectSourceSnapshot
{
    public static IEnumerable<string> Files(string root, string relative = "", CancellationToken token = default)
        => Enumerate(root, relative, ordered: true, token);

    private static IEnumerable<string> Enumerate(string root, string relative, bool ordered, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = relative.Length == 0 ? Path.GetFullPath(root) : PathBoundary.Resolve(root, relative);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
        {
            throw new StudioXException("PATH_LINK", "构建输入不接受目录链接。");
        }
        var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos();
        // 复制和外部调用保留逐目录顺序。快照会按完整相对路径排序，遍历时无需重复排序。
        foreach (var entry in ordered ? entries.OrderBy(item => item.Name, StringComparer.Ordinal) : entries)
        {
            token.ThrowIfCancellationRequested();
            var name = entry.Name;
            if (relative.Length == 0 && name is ".git" or ".studiox" or ".build")
            {
                continue;
            }
            PathBoundary.ValidateFileName(name);
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new StudioXException("PATH_LINK", "构建输入不接受链接：" + entry.FullName);
            }
            var child = relative.Length == 0 ? name : relative + "/" + name;
            if (entry is DirectoryInfo)
            {
                foreach (var file in Enumerate(root, child, ordered, token))
                {
                    yield return file;
                }
            }
            else
            {
                yield return child;
            }
        }
    }

    public static Task<string> HashAsync(string root, bool project, CancellationToken token)
        => Task.Run(() => SourceFingerprint.ComputeRelative(root, Inputs(root, project, token), token), token);

    internal static Task<(string Project, string Inputs)> HashPairAsync(string root, CancellationToken token)
        => Task.Run(() =>
        {
            using var inputs = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var project = SourceFingerprint.ComputeRelative(root, Inputs(root, true, token), token, inputs);
            return (project, Convert.ToHexString(inputs.GetHashAndReset()));
        }, token);

    private static IEnumerable<string> Inputs(string root, bool project, CancellationToken token)
    {
        var files = Enumerate(root, "", ordered: false, token);
        if (project)
        {
            files = files.Append(SourceFingerprint.ProjectFile);
        }
        return files.Order(StringComparer.Ordinal);
    }

    public static async Task CopyAsync(string source, string target, CancellationToken token)
    {
        Directory.CreateDirectory(target);
        // 枚举器仍逐个检查链接和排除目录。复制失败或取消时等全部句柄关闭后，调用方才可清理快照。
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = BuildParallelism.FileWorkers };
        await Parallel.ForEachAsync(Files(source, token: token), options, async (relative, stop) =>
        {
            var destination = PathBoundary.Resolve(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var input = File.OpenRead(PathBoundary.Resolve(source, relative));
            await using var output = File.Create(destination);
            await input.CopyToAsync(output, stop);
        });
    }
}
