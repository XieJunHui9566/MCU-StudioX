namespace StudioX.Engine;

using StudioX.Foundation;

/// <summary>只使用随软件分发的 Git；不依赖系统 PATH，不改写用户身份和全局配置。</summary>
public sealed partial class GitRepositoryService(string runtimeDirectory)
{
    public string RootDirectory { get; } = Path.GetFullPath(Path.Combine(runtimeDirectory, "git"));
    public string Executable => OperatingSystem.IsWindows() ? Path.Combine(RootDirectory, "cmd", "git.exe") : Path.Combine(RootDirectory, "bin", "git");
    public string CredentialManagerExecutable => OperatingSystem.IsWindows() ? Path.Combine(RootDirectory, "mingw64", "bin", "git-credential-manager.exe") : Path.Combine(RootDirectory, "bin", "git-credential-manager");
    public void RequireAvailable()
    {
        if (!File.Exists(Executable))
        {
            throw new StudioXException("GIT_MISSING", "内置 Git 组件缺失，请修复软件安装。"
                + (OperatingSystem.IsWindows() ? "开发环境请运行 tools/Prepare-GitRuntime.ps1 后重新编译。" : "Linux 预览需要准备私有 Git 组件。"));
        }
    }

    public void RequireCredentialManagerAvailable()
    {
        RequireAvailable();
        if (!File.Exists(CredentialManagerExecutable))
        {
            throw new StudioXException("GITHUB_GCM_MISSING", "内置 Git Credential Manager 缺失，请修复软件安装。");
        }
    }

    // URL 级配置可覆盖普通 credential.helper，因此对已验证的远端完整 URL 再清空并指定随包 GCM。
    // 命令级覆盖不改写用户 Git 配置，也不会触发用户装的其它 credential helper。
    internal IReadOnlyList<string> GitHubCredentialConfigArguments(string remoteUrl)
    {
        RequireCredentialManagerAvailable();
        if (string.IsNullOrWhiteSpace(remoteUrl) || remoteUrl.IndexOfAny(['\r', '\n', '\0']) >= 0
            || !Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath.Length < 2)
        {
            throw new StudioXException("GITHUB_REMOTE_URL", "GitHub HTTPS 远端地址无效，未调用凭据助手。");
        }
        var scope = "credential." + remoteUrl.TrimEnd('/') + ".helper=";
        return ["-c", "credential.helper=", "-c", scope, "-c", scope + "manager"];
    }

    public Dictionary<string, string> Environment()
    {
        RequireAvailable();
        if (OperatingSystem.IsLinux())
        {
            // 仅为子进程提供 IDE 私有 Git 路径；缺少凭据组件时仍由专门入口显式报错。
            return new(StringComparer.Ordinal)
            {
                ["PATH"] = string.Join(Path.PathSeparator, Path.Combine(RootDirectory, "bin"), Path.Combine(RootDirectory, "libexec", "git-core"), "/usr/bin", "/bin"),
                ["GIT_EXEC_PATH"] = Path.Combine(RootDirectory, "libexec", "git-core"),
                ["GIT_TEMPLATE_DIR"] = Path.Combine(RootDirectory, "share", "git-core", "templates"),
                ["GIT_PAGER"] = "cat",
                ["GIT_EDITOR"] = "false",
                ["GIT_SEQUENCE_EDITOR"] = "false",
                ["TERM"] = "xterm-256color",
                ["LANG"] = "C.UTF-8"
            };
        }
        return new(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = Path.Combine(RootDirectory, "cmd") + ";" + Path.Combine(RootDirectory, "mingw64", "bin") + ";" + Path.Combine(RootDirectory, "usr", "bin") + ";" + System.Environment.GetFolderPath(System.Environment.SpecialFolder.System),
            ["GIT_PAGER"] = "cat",
            ["GIT_EDITOR"] = "notepad.exe",
            ["GIT_SEQUENCE_EDITOR"] = "notepad.exe",
            ["TERM"] = "xterm-256color",
            ["LANG"] = "C.UTF-8"
        };
    }

    public async Task InitializeAsync(string directory, CancellationToken token = default)
    {
        RequireAvailable();
        // 新建流程在 staging 中执行，指定当前目录创建独立仓库，不误用父目录的仓库。
        if (Directory.Exists(Path.Combine(directory, ".git")) || File.Exists(Path.Combine(directory, ".git")))
        {
            throw new StudioXException("GIT_EXISTS", "目标目录已经包含 Git 仓库，未重新初始化。");
        }
        var result = await new ProcessRunner().RunAsync(new(Executable,
            ["init", "--template=", "--initial-branch=main", "."], directory, TimeSpan.FromSeconds(30),
            Environment())
        {
            RequiresUserAccess = true
        }, token);
        if (result.ExitCode != 0 || result.TimedOut)
        {
            throw new StudioXException("GIT_INIT", "Git 初始化失败：\n" + result.StandardOutput + result.StandardError);
        }
    }

    /// <summary>只给独立工程建仓。先在同一文件系统内完成初始化，再一次发布 .git，避免覆盖并发出现的仓库。</summary>
    public async Task<bool> InitializeUnversionedProjectAsync(string directory, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var root = new DirectoryInfo(directory);
        if (!CanInitialize(root))
        {
            return false;
        }
        RequireAvailable();
        var staging = PathBoundary.Resolve(root.FullName, ".studiox/git-init-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            await InitializeAsync(staging, token).ConfigureAwait(false);
            // 不改写已有工程的 .gitignore。私有构建输出默认从本地 Git 工作区排除。
            var exclude = PathBoundary.Resolve(staging, ".git/info/exclude");
            Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
            await File.WriteAllTextAsync(exclude, ".build/\nbuild/\ncmake-build-*/\n.studiox/debug.json\n.studiox/breakpoints.json\n*.user\n", token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!CanInitialize(root))
            {
                return false;
            }
            Directory.Move(PathBoundary.Resolve(staging, ".git"), Path.Combine(root.FullName, ".git"));
            return true;
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    private static bool CanInitialize(DirectoryInfo root)
    {
        // .git 也可能是 worktree 或子模块的指向文件，不解析其路径，不进入父仓库。
        for (var current = root; current is not null; current = current.Parent)
        {
            current.Refresh();
            if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(Path.Combine(current.FullName, ".git")).Attributes != (FileAttributes)(-1))

            {
                return false;
            }
            if (File.Exists(Path.Combine(current.FullName, "HEAD")) &&
                Directory.Exists(Path.Combine(current.FullName, "objects")) && Directory.Exists(Path.Combine(current.FullName, "refs")))

            {
                return false;
            }
        }
        return root.Parent is not null && File.Exists(PathBoundary.Resolve(root.FullName, ".studiox/project.json"));
    }
}
