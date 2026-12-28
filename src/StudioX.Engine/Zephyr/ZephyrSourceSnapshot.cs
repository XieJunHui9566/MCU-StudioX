namespace StudioX.Engine.Zephyr;

using StudioX.Foundation;

/// <summary>对 Zephyr 的 DTS、Kconfig、源文件和资源统一取快照，避免只检查 C 文件漏掉板级变化。</summary>
internal static class ZephyrSourceSnapshot
{
    internal static IEnumerable<string> Files(string root, CancellationToken token = default)
        => Enumerate(root, ordered: true, token);

    private static IEnumerable<string> Enumerate(string root, bool ordered, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos();
            foreach (var item in ordered ? entries.OrderBy(i => i.Name, StringComparer.Ordinal) : entries)
            {
                token.ThrowIfCancellationRequested();
                if (directory == root && item.Name is ".build" or "build" or ".git" or ".studiox")
                {
                    continue;
                }
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new StudioXException("ZEPHYR_SOURCE_LINK", "Zephyr 工程快照不接受目录链接或文件链接：" + item.FullName);
                }
                if (item is DirectoryInfo)
                {
                    pending.Push(item.FullName);
                }
                else
                {
                    yield return Path.GetRelativePath(root, item.FullName).Replace('\\', '/');
                }
            }
        }
    }

    internal static Task<string> HashAsync(string root, CancellationToken token)
        => Task.Run(() =>
        {
            var files = Enumerate(root, ordered: false, token).Order(StringComparer.Ordinal)
                .Select(relative => (relative, PathBoundary.Resolve(root, relative)));
            return SourceFingerprint.Compute(files, token);
        }, token);
}
