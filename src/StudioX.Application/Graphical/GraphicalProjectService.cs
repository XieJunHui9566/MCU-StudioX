namespace StudioX.Application;

using System.Text.Json;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>汇总已导出工程的声明与磁盘证据。配置来源和下载、调试能力分别取自适配器和器件支持表。</summary>
public sealed class GraphicalProjectService(string dataDirectory, GitRepositoryService? git = null)
{
    public GraphicalSnapshotService Snapshots { get; } = new(dataDirectory, git);

    public static GraphicalProjectInfo Describe(ProjectManifest project)
    {
        var adapter = GraphicalProjectAdapter.For(project)
            ?? throw new StudioXException("GRAPHICAL_PROJECT", "当前工程没有受支持的图形配置入口。");
        var capabilities = ProjectCapabilities.For(project);
        return new(adapter.Generator, GraphicalProjectAdapter.ConfigurationFile(project)!, project.DeviceId,
            project.CubeMx is not null ? "CMake" : project.Vendor?.TargetName is not null ? "MDK → CMake" : "厂商导出 → CMake",
            capabilities.Build, capabilities.Download, capabilities.Debug, GraphicalSources.Supports(project));
    }

    public Task<GraphicalReview> ReviewAsync(string root, ProjectManifest project, CancellationToken token) => Task.Run(async () =>
    {
        var info = Describe(project);
        GraphicalSnapshotReport? report = null;
        string? original = null, snapshotError = null;
        try
        {
            (report, original) = await Snapshots.CompareWithConfigurationAsync(root, info.ConfigurationFile, token);
        }
        catch (Exception error) when (error is StudioXException or IOException or UnauthorizedAccessException or JsonException)
        {
            // 损坏、被锁或超限时仍可查看资源与用户源码，但不能把未能比较当作没有变化。
            snapshotError = error.Message;
        }
        GraphicalHardwareReport hardware;
        try
        {
            hardware = await GraphicalHardwareService.ReadProjectAsync(root, project, true, token, original);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or StudioXException or JsonException)
        {
            // 生成器可能刚删除了配置或只写到一半。仍需让用户进入保护页恢复原文件。
            info = info with
            {
                TargetCurrent = false,
                Download = false,
                Debug = false
            };
            hardware = new([], [], ["配置未核对，生成完成后请重新打开工程或检查配置文件。"]);
        }
        if (project != await ProjectService.ReadForInspectionAsync(root, token))

        {
            throw new StudioXException("GRAPHICAL_CHANGED", "工程目标已改变，请重新打开工程后复核。");
        }
        return new GraphicalReview(info, report, hardware, snapshotError);
    }, token);

    // 只核对上一次 CMake 实际公布的文件列表，不解析或执行数据库中的命令。
    public static async Task<string[]> UnlistedAsync(string root, GraphicalSourcesPlan plan, CancellationToken token)
    {
        if (plan.Sources.Length == 0)
        {
            return [];
        }
        var path = PathBoundary.Resolve(root, ".build/compile_commands.json");
        if (!File.Exists(path))
        {
            return plan.Sources;
        }
        using var database = JsonDocument.Parse(await BoundedFile.ReadAllBytesAsync(path, 32 * 1024 * 1024, "GRAPHICAL_COMMANDS", token));
        var files = new HashSet<string>(HostPlatform.PathComparer);
        foreach (var item in database.RootElement.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (!item.TryGetProperty("file", out var key) || key.GetString() is not { Length: > 0 } file)
            {
                continue;
            }
            var directory = item.TryGetProperty("directory", out var folder) ? folder.GetString() : null;
            files.Add(Path.GetFullPath(file, directory is null ? root : Path.GetFullPath(directory, root)));
        }
        return plan.Sources.Where(relative => !files.Contains(PathBoundary.Resolve(root, relative))).ToArray();
    }
}
