using StudioX.Application;
using StudioX.Foundation;

internal static class ProjectInitChecks
{
    public static async Task RunAsync(string runtime)
    {
        // 工程放在源码仓库之外；仓库内的子目录必须走父仓库保护。
        var sandbox = Directory.CreateTempSubdirectory("StudioX-Git-");
        var data = Path.Combine(sandbox.FullName, "user");
        var originalGitDir = Environment.GetEnvironmentVariable("GIT_DIR");
        try
        {
            await using var services = new WorkbenchService(runtime, data);
            var automatic = services.ProjectGit;
            var calls = 0;
            void Check(bool ok, string label)
            {
                if (!ok)
                {
                    throw new InvalidOperationException(label);
                }
                Console.WriteLine("PASS " + label);
                calls++;
            }
            async Task<string> Git(string directory, params string[] arguments)
            {
                var result = await new ProcessRunner().RunAsync(new(services.Git.Executable, arguments, directory,
                    TimeSpan.FromSeconds(15), services.Git.Environment()));
                if (!result.Success)
                {
                    throw new InvalidOperationException(result.StandardError);
                }
                return result.StandardOutput.Trim();
            }
            async Task<string> Project(string name)
            {
                var root = Path.Combine(sandbox.FullName, name, "sketch");
                await services.Arduino.CreateAsync("sketch", "uno", root);
                return root;
            }
            static string Repository(string root) => Path.Combine(root, ".git");

            Check(await automatic.IsEnabledAsync(), "automatic Git is enabled by default");
            var redirected = Path.Combine(sandbox.FullName, "injected.git");
            Environment.SetEnvironmentVariable("GIT_DIR", redirected);
            var created = await Project("含 空格");
            Check(!Directory.Exists(redirected) && await Git(created, "symbolic-ref", "--short", "HEAD") == "main",
                "new projects initialize main with bundled Git regardless of the host GIT_DIR");
            Check(await Git(created, "ls-files") == "" && await Git(created, "remote") == "" &&
                !File.Exists(Path.Combine(Repository(created), "refs/heads/main")), "no index entries, commits or remotes");

            await automatic.SetEnabledAsync(false);
            var existing = await Project("已有工程");
            Check(!await new ProjectGitService(services.Git, data).IsEnabledAsync() &&
                !await automatic.EnsureInitializedAsync(existing) && !Directory.Exists(Repository(existing)),
                "disabled preference persists for both create and reopen");
            await automatic.SetEnabledAsync(true);
            var ignore = Path.Combine(existing, ".gitignore");
            await File.WriteAllTextAsync(ignore, "my-build/\n");
            var results = await Task.WhenAll(automatic.EnsureInitializedAsync(existing), automatic.EnsureInitializedAsync(existing));
            Check(results.Count(x => x) == 1 && Directory.Exists(Repository(existing)) &&
                !Directory.EnumerateDirectories(Path.Combine(existing, ".studiox"), "git-init-*").Any(),
                "concurrent opens publish exactly one repository without scratch directories");
            Check(await File.ReadAllTextAsync(ignore) == "my-build/\n" &&
                await Git(existing, "check-ignore", ".build/main.o") == ".build/main.o", "local excludes preserve existing .gitignore");
            await Git(existing, "add", "--", ".gitignore");
            var index = Path.Combine(Repository(existing), "index");
            var oldIndex = await File.ReadAllBytesAsync(index);
            var createdAgain = await automatic.EnsureInitializedAsync(existing);
            var currentIndex = await File.ReadAllBytesAsync(index);
            Check(!createdAgain && oldIndex.SequenceEqual(currentIndex),
                "existing staged index remains unchanged");
            var child = await Project(Path.Combine("已有工程", "sketch", "nested"));
            Check(!Directory.Exists(Repository(child)) && !await automatic.EnsureInitializedAsync(child),
                "projects inside an existing repository do not create nested repositories");
            await automatic.SetEnabledAsync(false);
            Check(!await automatic.EnsureInitializedAsync(existing) && Directory.Exists(Repository(existing)),
                "turning off automatic Git preserves existing repositories");
            var linked = await Project("linked");
            var cancelled = await Project("cancelled");
            await File.WriteAllTextAsync(Repository(linked), "gitdir: ../other/.git\n");
            await automatic.SetEnabledAsync(true);
            Check(!await automatic.EnsureInitializedAsync(linked) && await File.ReadAllTextAsync(Repository(linked)) == "gitdir: ../other/.git\n",
                "worktree files are never followed or overwritten");
            Check(!await automatic.EnsureInitializedAsync(sandbox.FullName), "a non-project directory is not initialized");
            try
            {
                await automatic.EnsureInitializedAsync(cancelled, new CancellationToken(true));
                throw new InvalidOperationException("expected cancellation");
            }
            catch (OperationCanceledException)
            {
                Check(!Directory.Exists(Repository(cancelled)), "a cancelled request leaves no repository");
            }
            await File.WriteAllTextAsync(Path.Combine(data, "project-git.json"), """{"formatVersion":2,"enabled":true}""");
            try
            {
                await automatic.EnsureInitializedAsync(cancelled);
                throw new InvalidOperationException("expected unsupported preference rejection");
            }
            catch (StudioXException error) when (error.Code == "GIT_PREFERENCE")
            {
                Check(!Directory.Exists(Repository(cancelled)), "an unsupported preference never opts a user in");
            }
            Console.WriteLine($"Passed {calls} project Git checks.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_DIR", originalGitDir);
            // git add 在 Windows 上创建只读的松散对象。仅清理本次隔离夹具中的文件。
            var scan = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in sandbox.EnumerateFiles("*", scan))

            {
                if (file.IsReadOnly)
                {
                    file.IsReadOnly = false;
                }
            }
            sandbox.Delete(recursive: true);
        }
    }
}
