namespace StudioX.Application.Mcp;

using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>仅返回当前工程的结构化声明和位置。历史全文与恢复操作留在桌面审阅页。</summary>
internal sealed class GraphicalProjectMcpTools(McpSessionContext context) : StudioXMcpToolProvider(context)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Plan(string Id, ProjectManifest Project, GraphicalSourcesSettings Original, GraphicalSourcesPlan Preview);
    private Plan? current;

    [McpServerTool(Name = "graphical_resources", ReadOnly = true)]
    [Description("读取 CubeMX、AT32、GD32、PY32 图形配置中的硬件资源、参数和相关源码行。symbol 可按 huart1、USART1、PA9 等标识符查询。offset 分页。缺失项不能判断为空闲。")]
    public async Task<string> ResourcesAsync(string? symbol = null, int offset = 0, CancellationToken cancellationToken = default)
    {
        if (offset < 0 || symbol?.Length > 128)
        {
            throw new StudioXException("GRAPHICAL_QUERY", "请检查标识符长度与分页起点。");
        }
        var project = await RequireWorkspaceProjectAsync(cancellationToken);
        var info = GraphicalProjectService.Describe(project);
        var hardware = await GraphicalHardwareService.ReadProjectAsync(Project, project, true, cancellationToken);
        var resources = string.IsNullOrWhiteSpace(symbol) ? hardware.Resources : hardware.Find(symbol.Trim());
        var rows = resources.Skip(offset).Take(12).Select(r => new
        {
            r.Kind,
            r.Name,
            r.Value,
            r.Line,
            locations = r.Locations.Take(3),
            references = r.Locations.Count
        });
        return JsonSerializer.Serialize(new
        {
            project = info,
            scope = "diskOnly",
            hardwareProbed = false,
            availability = "unknown",
            offset,
            total = resources.Count,
            resources = rows,
            warnings = hardware.Warnings.Take(5)
        }, Json);
    }

    [McpServerTool(Name = "graphical_changes", ReadOnly = true)]
    [Description("比较再生成前恢复点和已保存工程，查看保留区风险、引脚复用、外设与时钟影响及代码位置。按 offset 分页。仅报告风险和位置，不返回历史源码；恢复需用户在「Git 图谱 → 快照与恢复」中预览确认。")]
    public async Task<string> ChangesAsync(int offset = 0, CancellationToken cancellationToken = default)
    {
        if (offset < 0)
        {
            throw new StudioXException("GRAPHICAL_QUERY", "分页起点不能为负。");
        }
        var project = await RequireWorkspaceProjectAsync(cancellationToken);
        var review = await Services.GraphicalProjects.ReviewAsync(Project, project, cancellationToken);
        var snapshot = review.Snapshot;
        return JsonSerializer.Serialize(new
        {
            review.Project,
            snapshotStatus = review.SnapshotError != null ? "unavailable" : snapshot == null ? "missing" : "compared",
            hasSnapshot = snapshot != null,
            created = snapshot?.Created,
            preserved = snapshot?.Preserved,
            atRisk = snapshot?.AtRisk,
            offset,
            fileCount = snapshot?.Changes.Count,
            impactCount = review.Hardware.Impacts.Count,
            files = snapshot?.Changes.Skip(offset).Take(10).Select(c => new { c.Path, c.Kind, c.Preserved, c.AtRisk }),
            impacts = review.Hardware.Impacts.Skip(offset).Take(10).Select(i => new
            {
                i.Kind,
                i.Name,
                i.Description,
                i.Potential,
                locations = i.Locations.Take(3)
            }),
            warnings = (snapshot?.Warnings ?? []).Concat(review.Hardware.Warnings).Take(6)
        }, Json);
    }

    [McpServerTool(Name = "graphical_sources_preview", ReadOnly = true)]
    [Description("读取或预览图形工程独立源码目录和宏，检查上次编译数据库。省略参数读取原配置。enabled、directories、definitions、target 可覆盖设置，空 target 自动选唯一目标。预览不会修改文件。")]
    public async Task<string> PreviewAsync(bool? enabled = null, string[]? directories = null, string[]? definitions = null,
        string? target = null, CancellationToken cancellationToken = default)
    {
        var project = await RequireWorkspaceProjectAsync(cancellationToken);
        if (!GraphicalProjectService.Describe(project).ManagedSources)

        {
            throw new StudioXException("GRAPHICAL_SOURCES", "此工程不支持独立源码目录。");
        }
        var original = await GraphicalSources.ReadAsync(Project, cancellationToken);
        var requested = new GraphicalSourcesSettings(enabled ?? original.Enabled, directories ?? original.Directories,
            definitions ?? original.Definitions, target is null ? original.Target : string.IsNullOrWhiteSpace(target) ? null : target);
        var plan = await GraphicalSources.PreviewAsync(Project, requested, cancellationToken);
        var unlisted = await GraphicalProjectService.UnlistedAsync(Project, plan, cancellationToken);
        var draft = new Plan(Guid.NewGuid().ToString("N"), project, original, plan);
        Interlocked.Exchange(ref current, draft);
        return JsonSerializer.Serialize(new
        {
            preview_id = draft.Id,
            plan.Settings,
            plan.MissingDirectories,
            sourceCount = plan.Sources.Length,
            sources = plan.Sources.Take(40),
            includes = plan.IncludeDirectories.Take(30),
            missingFromLastDatabase = unlisted.Length,
            unlisted = unlisted.Take(20)
        }, Json);
    }

    [McpServerTool(Name = "graphical_sources_apply", Destructive = true)]
    [Description("申请 FileWrite 权限，确认最新 graphical_sources_preview 返回的 preview_id 后保存独立源码配置并建立检查点。不会修改厂商导出文件。需重新编译验证。")]
    public async Task<string> ApplyAsync(string preview_id, CancellationToken cancellationToken = default)
    {
        var draft = Volatile.Read(ref current);
        if (draft == null || draft.Id != preview_id)
        {
            throw Stale();
        }
        var plan = draft.Preview;
        var settings = plan.Settings;
        await RequireSavedDocumentsAsync();
        await RequireApprovalAsync("graphical_sources_apply",
            $"保存 {GraphicalSources.RelativePath}，{(settings.Enabled ? "启用" : "停用")}自动登记，含后续新增文件。目标 {settings.Target ?? "自动"}，当前 {plan.Sources.Length} 个源码。\n" +
            $"目录 {string.Join("、", settings.Directories)}\n宏 {string.Join("、", settings.Definitions)}",
            StudioXMcpPermission.FileWrite, cancellationToken);
        await RequireSavedDocumentsAsync();
        using var lease = Context.BeginProjectWrite(cancellationToken);
        if (Services.Debugger.IsActive || draft.Project != await RequireWorkspaceProjectAsync(cancellationToken))
        {
            throw Stale();
        }
        var latest = await GraphicalSources.PreviewAsync(Project, settings, cancellationToken);
        if (!plan.Sources.SequenceEqual(latest.Sources) || !plan.IncludeDirectories.SequenceEqual(latest.IncludeDirectories) ||
            !plan.MissingDirectories.SequenceEqual(latest.MissingDirectories) ||
            !ReferenceEquals(Interlocked.CompareExchange(ref current, null, draft), draft))
        {
            throw Stale();
        }
        var capture = Context.Checkpoints.Capture("graphical_sources_apply");
        var saved = false;
        await GraphicalSources.SaveAsync(Project, settings, cancellationToken, files =>
        {
            capture(files);
            saved = files.Count > 0;
        }, draft.Original);
        if (saved)
        {
            Context.AgentEditor?.RecordVerification("源码登记配置已改变，请重新编译。");
        }
        return JsonSerializer.Serialize(new
        {
            saved,
            unchanged = !saved,
            path = GraphicalSources.RelativePath
        });

        static StudioXException Stale() => new("GRAPHICAL_CHANGED", "当前预览无效、工程已变化或正在调试，请重新预览。");
    }
}
