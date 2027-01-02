namespace StudioX.Application;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>外部图形生成前的单工程恢复点。数据仅放在独立用户目录，未经确认不会替换上次快照。</summary>
public sealed partial class GraphicalSnapshotService(string dataDirectory, GitRepositoryService? git = null)
{
    private const int FileLimit = 4 * 1024 * 1024;
    private const int TotalLimit = 24 * 1024 * 1024;
    private const int CountLimit = 4096;
    private const string Error = "GRAPHICAL_SNAPSHOT";
    private sealed record Image(string Project, DateTimeOffset Created, Dictionary<string, byte[]> Files, string[] Warnings,
        GraphicalSnapshotGit? Git = null);
    private sealed record Snapshot(string Id, Image Image);

    // 仅收集生成器和开发者可维护的文件。不跟随重解析点，也不把 SDK、对象、IDE 凭据卷入恢复。
    private static bool SkipDirectory(string name) => name.StartsWith("cmake-build-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith('.') || name.ToLowerInvariant() is "build" or "debug" or "release" or "output" or "objects" or "listings" or
        "drivers" or "cmsis" or "libraries" or "middlewares" or "sdk" or "firmware_library" or "node_modules" or "third_party" or
        "cmakefiles" or "lvgl";

    private static bool Include(string name) => name.ToLowerInvariant() is "cmakelists.txt" or "makefile" or ".mxproject" or
        ".project" or ".cproject" or "cmakepresets.json" or "cmakeuserpresets.json" ||
        Path.GetExtension(name).ToLowerInvariant() is ".ioc" or ".pysprj" or ".atwp" or ".gdc" or ".uvprojx" or ".uvproj" or
            ".cmake" or ".mk" or ".ld" or ".sct" or ".icf" or ".s" or ".asm" or ".c" or ".cpp" or ".cc" or ".cxx" or
            ".h" or ".hpp" or ".hh" or ".hxx" or ".inc" or ".inl";

    private static string Key(string root) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant())));

    private string Index(string root)
    {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)

        {
            throw new StudioXException(Error, "工程根目录不能是链接。");
        }
        var index = PathBoundary.Resolve(dataDirectory, "graphical-snapshots/" + Key(root) + ".json");
        if (index.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, HostPlatform.PathComparison))

        {
            throw new StudioXException(Error, "再生成快照必须位于工程之外。");
        }
        return index;
    }

    private static string Digest(Image image)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Append(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\0"));
        Append(image.Project);
        Append(image.Created.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        foreach (var (path, data) in image.Files.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            Append(path);
            hash.AppendData(SHA256.HashData(data));
        }
        foreach (var warning in image.Warnings)
        {
            Append(warning);
        }
        // 没有 Git 基线时维持原摘要，旧版恢复点不必重写。
        if (image.Git is { } baseline)
        {
            Append("git-v1");
            Append(baseline.Prefix);
            Append(baseline.Branch ?? "");
            Append(baseline.Head ?? "");
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private async Task<Snapshot?> ReadAsync(string root, CancellationToken token)
    {
        var index = Index(root);
        if (!File.Exists(index))
        {
            return null;
        }
        Snapshot snapshot;
        try
        {
            snapshot = await JsonStore.ReadBoundedAsync<Snapshot>(index, 48 * 1024 * 1024, Error, token);
        }
        catch (JsonException ex)
        {
            throw new StudioXException(Error, $"再生成快照损坏，已阻止恢复。{ex.Message}", ex);
        }
        if (snapshot.Image is not { Files.Count: > 0 and <= CountLimit, Warnings.Length: <= 17 } image ||
            image.Project != Key(root) || image.Files.Values.Any(bytes => bytes == null || bytes.Length > FileLimit) ||
            image.Files.Values.Sum(bytes => (long)bytes.Length) > TotalLimit ||
            image.Files.Keys.Distinct(HostPlatform.PathComparer).Count() != image.Files.Count ||
            image.Git is { } baseline && !ValidGit(baseline) ||
            snapshot.Id != Digest(image))

        {
            throw new StudioXException(Error, "再生成快照校验失败，已阻止恢复。");
        }
        foreach (var path in image.Files.Keys)
        {
            token.ThrowIfCancellationRequested();
            if (!Include(Path.GetFileName(path)) || path.Split('/').SkipLast(1).Any(SkipDirectory))

            {
                throw new StudioXException(Error, $"快照包含不受支持的路径 {path}。");
            }
            _ = PathBoundary.Resolve(root, path);
        }
        return snapshot with
        {
            Image = image with
            {
                Files = new(image.Files, HostPlatform.PathComparer)
            }
        };
    }

    private static async Task<Image> ScanAsync(string root, CancellationToken token)
    {
        var project = await ProjectService.ReadForInspectionAsync(root, token);
        if (GraphicalProjectAdapter.For(project) == null)

        {
            throw new StudioXException(Error, "请先打开已关联图形配置软件的工程。");
        }
        var files = new Dictionary<string, byte[]>(HostPlatform.PathComparer);
        var warnings = new List<string>();
        var remaining = TotalLimit;
        var directories = new Stack<string>();
        directories.Push("");
        var visited = 0;
        var service = new ProjectFileService();
        while (directories.TryPop(out var folder))
        {
            foreach (var entry in service.Enumerate(root, folder, token))
            {
                if (++visited > 50000)
                {
                    throw new StudioXException(Error, "待核对目录项超过 50,000 项，未替换原快照。请单独备份工程。");
                }
                if (entry.IsDirectory ? SkipDirectory(entry.Name) : !Include(entry.Name))
                {
                    continue;
                }
                if (entry.IsLink)
                {
                    if (warnings.Count < 16)
                    {
                        warnings.Add("未保护链接 " + entry.RelativePath);
                    }
                    else if (warnings.Count == 16)
                    {
                        warnings.Add("另有链接未列出，请单独备份。");
                    }
                    continue;
                }
                if (entry.IsDirectory)
                {
                    directories.Push(entry.RelativePath);
                    continue;
                }
                var path = PathBoundary.Resolve(root, entry.RelativePath);
                if (files.Count >= CountLimit || new FileInfo(path).Length > Math.Min(remaining, FileLimit))

                {
                    throw new StudioXException(Error, $"再生成保护超限，单文件最多 4 MiB，合计 24 MiB、4,096 个文件。未替换原快照，请单独备份。涉及 {entry.RelativePath}");
                }
                var bytes = await BoundedFile.ReadAllBytesAsync(path, Math.Min(remaining, FileLimit), Error, token);
                remaining -= bytes.Length;
                files.Add(entry.RelativePath, bytes);
            }
        }
        return new(Key(root), DateTimeOffset.UtcNow, files, [.. warnings]);
    }

    public Task<GraphicalSnapshotReport> CaptureAsync(string root, CancellationToken token = default, string? replaceId = null) => Task.Run(async () =>
    {
        var index = Index(root);
        Directory.CreateDirectory(Path.GetDirectoryName(index)!);
        using var lease = Acquire(root);
        var old = await ReadAsync(root, token);
        if (replaceId != null && old?.Id != replaceId)
        {
            throw Stale();
        }
        var (head, warning) = await ReadGitAsync(root, token);
        var current = (await ScanAsync(root, token)) with
        {
            Git = head
        };
        if (old != null)
        {
            var report = Compare(old, current, token);
            if (replaceId == null || report.Changes.Count == 0 && (head == null || old.Image.Git == head))

            {
                return WithGit(report, head, warning);
            }
        }
        if (current.Files.Count == 0)
        {
            throw new StudioXException(Error, "未找到可保护的工程文件，未替换原快照。");
        }
        var snapshot = new Snapshot(Digest(current), current);
        var saved = Compare(snapshot, current, token);
        await JsonStore.WriteAsync(index, snapshot, token);
        return WithGit(saved, head, warning);
    }, token);

    private static bool ValidGit(GraphicalSnapshotGit value) =>
        value.Prefix is { Length: > 0 and <= 32768 } && !value.Prefix.Contains('\0') &&
        (value.Branch != null || value.Head != null) &&
        (value.Branch == null || value.Branch.Length is > 0 and <= 1024 && !value.Branch.Any(char.IsControl)) &&
        (value.Head == null || value.Head.Length is 40 or 64 && value.Head.All(Uri.IsHexDigit));

    private async Task<(GraphicalSnapshotGit? Head, string? Warning)> ReadGitAsync(string root, CancellationToken token)
    {
        if (git == null)
        {
            return (null, null);
        }
        try
        {
            var state = await git.ReadSnapshotHeadAsync(root, token);
            return state is { } head ? (new(head.Branch, head.Head, head.Prefix), null) : (null, null);
        }
        catch (Exception ex) when (ex is StudioXException or IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            // 仓库离线或工具缺失时继续提供原有磁盘快照，保留原始原因供工作台显示。
            return (null, "未能读取 Git 分支，仍可使用本地恢复点。" + ex.Message);
        }
    }

    private static GraphicalSnapshotReport WithGit(GraphicalSnapshotReport report, GraphicalSnapshotGit? head, string? warning) =>
        report with
        {
            CurrentGit = head,
            GitWarning = warning ?? (report.Git != null && head == null ? "当前无法确认原仓库，请在恢复前核对分支。" : null)
        };

    /// <summary>仅在打开恢复点或手动刷新时核对当前分支。文件监听使用 CompareAsync，不启动 Git。</summary>
    public async Task<GraphicalSnapshotReport?> ReviewAsync(string root, CancellationToken token = default)
    {
        var report = await CompareAsync(root, token).ConfigureAwait(false);
        if (report == null)
        {
            return null;
        }
        var (head, warning) = await ReadGitAsync(root, token).ConfigureAwait(false);
        return WithGit(report, head, warning);
    }

    public Task<GraphicalSnapshotReport?> CompareAsync(string root, CancellationToken token = default) => Task.Run(async () =>
        (await CompareWithConfigurationAsync(root, null, token)).Report, token);

    // 整体审阅和硬件影响必须引用同一个恢复点，避免重复解码整份源码或在期间切换基线。
    internal async Task<(GraphicalSnapshotReport? Report, string? Original)> CompareWithConfigurationAsync(
        string root, string? configuration, CancellationToken token)
    {
        var snapshot = await ReadAsync(root, token);
        if (snapshot == null)
        {
            return (null, null);
        }
        var report = Compare(snapshot, await ScanAsync(root, token), token);
        var original = configuration != null && snapshot.Image.Files.TryGetValue(configuration, out var bytes)
            ? Decode(bytes, token)?.Text : null;
        return (report, original);
    }

    public Task<string?> ReadBaselineAsync(string root, string path, CancellationToken token = default) => Task.Run(async () =>
    {
        _ = PathBoundary.Resolve(root, path);
        var snapshot = await ReadAsync(root, token);
        if (snapshot == null || !snapshot.Image.Files.TryGetValue(path, out var bytes))
        {
            return null;
        }
        return Decode(bytes, token)?.Text;
    }, token);

    private FileStream Acquire(string root) => new(PathBoundary.Resolve(dataDirectory, "graphical-snapshots/" + Key(root) + ".lease"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    private static StudioXException Stale() => new(Error, "恢复点、Git 版本或磁盘文件已变化，请刷新后重新预览。");
}
