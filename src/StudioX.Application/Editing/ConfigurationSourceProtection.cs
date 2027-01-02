namespace StudioX.Application.Editing;

using StudioX.Engine;
using StudioX.Foundation;

/// <summary>在交给外部生成器之前留存常被改写的文件，包括从未在编辑器中打开的 main.c。</summary>
public static class ConfigurationSourceProtection
{
    public static async Task<(int Count, string? Warning)> CaptureAsync(ProjectFileService files, LocalHistoryService history,
        string root, ProjectManifest project, IEnumerable<string> openPaths, CancellationToken token)
    {
        var (count, warning, risk, error) = await CaptureForLaunchAsync(files, history, root, project, openPaths, token).ConfigureAwait(false);
        if (error != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
        return (count, risk is null ? warning : warning is null ? risk.Warning : warning + "\n" + risk.Warning);
    }

    public static Task<(int Count, string? Warning, CubeMxSourceRisk? SourceRisk, Exception? HistoryError)> CaptureForLaunchAsync(
        ProjectFileService files, LocalHistoryService history, string root, ProjectManifest project,
        IEnumerable<string> openPaths, CancellationToken token) => Task.Run(async () =>
    {
        var editor = ProjectConfigurationLauncher.For(project)
            ?? throw new StudioXException("PROJECT_CONFIGURATION", "没有关联的图形配置。");
        var (file, warning) = await editor.CheckConfigurationAsync(root, project, token);
        CubeMxSourceRisk? sourceRisk = null;
        try
        {
            // 先核对入口，即使历史容量不足或其他源码不可读，也保留第一处风险和配置警告。
            SourceDocument? main = null;
            if (editor == ProjectConfigurationLauncher.CubeMx &&
                File.Exists(PathBoundary.Resolve(root, CubeMxSourceProtection.MainPath)))
            {
                main = await files.ReadAsync(root, CubeMxSourceProtection.MainPath, token);
                sourceRisk = CubeMxSourceProtection.FindRisk(main);
            }
            var count = await CaptureFilesAsync(files, history, root, project, openPaths, file, main, token);
            return (count, warning, sourceRisk, (Exception?)null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException ||
            error is StudioXException { Code: "HISTORY_SIZE" or "EDITOR_FILE_SIZE" or "EDITOR_ENCODING" or "EDITOR_BINARY" })
        {
            token.ThrowIfCancellationRequested();
            return (0, warning, sourceRisk, error);
        }
    }, token);

    private static async Task<int> CaptureFilesAsync(ProjectFileService files, LocalHistoryService history,
        string root, ProjectManifest project, IEnumerable<string> openPaths, string file, SourceDocument? main,
        CancellationToken token)
    {
        var configuration = Path.GetRelativePath(root, file).Replace('\\', '/');
        var entry = project.Kind == ProjectKind.CubeMx ? CubeMxSourceProtection.MainPath : project.EntryFile!;
        var sourceDirectory = Path.GetDirectoryName(entry)!.Replace('\\', '/');
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { configuration, entry };
        if (main != null)
        {
            paths.Add(main.RelativePath);
        }
        // CubeMX 再生成会同时更新 MDK 描述，保留原目标、文件列表和构建选项的文本。
        if (project.Vendor is { Generator: LegacyMdkService.Generator, StandaloneCMake: false } mdk)
        {
            paths.Add(mdk.ConfigurationFile);
        }
        // 不递归扫描 SDK。工程入口、已打开的源码、入口同目录及相邻 inc 目录覆盖常见生成位置。
        foreach (var path in openPaths.Where(IsSource))
        {
            paths.Add(path);
        }
        AddDirectory(sourceDirectory);
        if (Path.GetFileName(sourceDirectory).Equals("src", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(sourceDirectory)?.Replace('\\', '/');
            AddDirectory(string.IsNullOrEmpty(parent) ? "Inc" : parent + "/Inc");
        }
        var count = 0;
        long chars = 0;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(PathBoundary.Resolve(root, path)))
            {
                continue;
            }
            var source = main != null && path.Equals(main.RelativePath, StringComparison.OrdinalIgnoreCase)
                ? main : await files.ReadAsync(root, path, token);
            chars += source.Text.Length;
            if (count == 128 || chars > 8 * 1024 * 1024)

            {
                throw new StudioXException("HISTORY_SIZE", "待保护的生成文件过多，请先单独备份工程。");
            }
            await history.CaptureAsync(root, path, source.Text, "打开图形配置前", token);
            count++;
        }
        return count;

        static bool IsSource(string path) => Path.GetExtension(path).ToLowerInvariant() is ".c" or ".h" or ".cpp" or ".hpp" or ".s";
        void AddDirectory(string folder)
        {
            if (folder.Length > 0 && !Directory.Exists(PathBoundary.Resolve(root, folder)))
            {
                return;
            }
            foreach (var file in files.Enumerate(root, folder, token))
            {
                if (!file.IsDirectory && !file.IsLink && IsSource(file.RelativePath))
                {
                    paths.Add(file.RelativePath);
                }
                if (paths.Count > 128)
                {
                    break;
                }
            }
        }
    }
}
