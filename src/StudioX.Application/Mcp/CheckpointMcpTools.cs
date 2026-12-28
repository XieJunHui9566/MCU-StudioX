namespace StudioX.Application.Mcp;

using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

internal sealed class CheckpointMcpTools(McpSessionContext context) : StudioXMcpToolProvider(context)
{
    [McpServerTool(Name = "project_checkpoint_list", ReadOnly = true)]
    [Description("列出本会话最近的源码直接写入、AG32 引脚、连连看和逻辑工作流配置检查点。只含文件摘要，最多 32 组或 32 MiB，不含编辑器缓冲区、硬件、Git、个人 IP 库和构建产物。")]
    public string List() => JsonSerializer.Serialize(new
    {
        scope = "session",
        checkpoints = Context.Checkpoints.Entries.Reverse().Select(e =>
        {
            // 32 组同时出现时也保留每个句柄，长路径仅省略整项，绝不截断成另一个合法路径。
            var paths = SummarizedPaths(e.Files, 640);
            return new
            {
                id = e.Id,
                tool = e.Tool,
                created = e.Created,
                restored = e.Restored,
                fileCount = e.Files.Length,
                filesTruncated = paths.Length != e.Files.Length,
                files = paths.Select(f => new { path = f.Path, created = f.Before == null, removed = f.After == null })
            };
        })
    });

    private static Engine.ProjectFileDelta[] SummarizedPaths(Engine.ProjectFileDelta[] files, int budget)
    {
        var count = 0;
        foreach (var file in files)
        {
            budget -= JsonEncodedText.Encode(file.Path).EncodedUtf8Bytes.Length + 48;
            if (budget < 0)
            {
                break;
            }
            count++;
        }
        return files[..count];
    }

    [McpServerTool(Name = "project_checkpoint_restore", Destructive = true)]
    [Description("仅用户明确要求撤回时，用 project_checkpoint_list 返回的 id 整组恢复磁盘文件。会移除本次新增文件。需独立 CheckpointRestore 授权；未保存、工程目标变化、任一内容冲突均拒绝。恢复后必须重新验证。")]
    public async Task<string> RestoreAsync(string id, CancellationToken cancellationToken = default)
    {
        await RequireWorkspaceProjectAsync(cancellationToken);
        var entry = Context.Checkpoints.Find(id);
        await RequireSavedDocumentsAsync();
        await RequireApprovalAsync("project_checkpoint_restore",
            $"恢复 {entry.Tool} 的 {entry.Files.Length} 个文件，其中移除新增文件 {entry.Files.Count(f => f.Before == null)} 个。\n" +
            string.Join('\n', entry.Files.Select(f => (f.Before == null ? "移除 " : "恢复 ") + f.Path)),
            StudioXMcpPermission.CheckpointRestore, cancellationToken);
        await Context.Checkpoints.RestoreAsync(id, RequireSavedDocumentsAsync, cancellationToken);
        Context.AgentEditor?.RecordVerification("已恢复磁盘检查点，请重新验证。");
        var paths = SummarizedPaths(entry.Files, 24_000);
        return JsonSerializer.Serialize(new
        {
            restored = true,
            id,
            fileCount = entry.Files.Length,
            filesTruncated = paths.Length != entry.Files.Length,
            files = paths.Select(f => f.Path),
            needsVerification = true
        });
    }
}
