namespace StudioX.Engine;

using StudioX.Foundation;

public sealed partial class GitRepositoryService
{
    /// <summary>恢复点只读 HEAD，允许工程位于父仓库内。与提交图谱的写操作边界分开。</summary>
    public async Task<(string? Branch, string? Head, string Prefix)?> ReadSnapshotHeadAsync(
        string directory, CancellationToken token = default)
    {
        var root = Path.GetFullPath(directory);
        var owner = new DirectoryInfo(root);
        while (owner != null && !Path.Exists(Path.Combine(owner.FullName, ".git")))
        {
            token.ThrowIfCancellationRequested();
            owner = owner.Parent;
        }
        if (owner == null)
        {
            return null;
        }
        if ((File.GetAttributes(Path.Combine(owner.FullName, ".git")) & FileAttributes.ReparsePoint) != 0)

        {
            throw new StudioXException("GIT_SNAPSHOT", "Git 元数据目录是链接，未读取分支。");
        }
        var prefix = Path.GetRelativePath(owner.FullName, root).Replace(Path.DirectorySeparatorChar, '/');
        var environment = Environment();
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["GIT_OPTIONAL_LOCKS"] = "0";
        environment["GIT_NO_LAZY_FETCH"] = "1";
        async Task<string> ReadAsync(params string[] args)
        {
            var request = new ProcessRequest(Executable,
                ["--no-pager", "--no-replace-objects", "-c", "core.fsmonitor=false", "-c", "core.hooksPath=/dev/null", .. args],
                owner.FullName, TimeSpan.FromSeconds(4), environment)
            {
                WriteDirectories = []
            };
            return Checked(await graphRunner.RunAsync(request, token), "读取恢复点分支").TrimEnd('\r', '\n');
        }

        // 从同一条引用记录取得分支和提交，避免分两次读时碰上切换分支。未首次提交的 HEAD 没有对象。
        var line = await ReadAsync("for-each-ref", "--include-root-refs", "--format=%(objectname)%09%(symref)", "HEAD");
        string? head = null;
        string branch;
        if (line.Length == 0)

        {
            branch = await ReadAsync("symbolic-ref", "HEAD");
        }
        else
        {
            var parts = line.Split('\t');
            if (parts.Length != 2)
            {
                throw new StudioXException("GIT_SNAPSHOT", "Git HEAD 记录格式无效。");
            }
            head = parts[0];
            RequireHash(head);
            branch = parts[1];
            if (branch.Length == 0)
            {
                return (null, head, prefix);
            }
        }
        const string local = "refs/heads/";
        if (!branch.StartsWith(local, StringComparison.Ordinal) || branch.Length <= local.Length ||
            branch.Length > 1024 || branch.Any(char.IsControl))

        {
            throw new StudioXException("GIT_SNAPSHOT", "Git HEAD 没有指向有效本地分支。");
        }
        return (branch[local.Length..], head, prefix);
    }
}
