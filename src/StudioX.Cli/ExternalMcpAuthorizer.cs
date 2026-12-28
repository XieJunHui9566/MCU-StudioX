namespace StudioX.Cli;

using StudioX.Application;
using StudioX.Application.Mcp;
using StudioX.Foundation;

/// <summary>启动 CLI MCP 即建立当前工程的外部 Agent 会话；不使用交互弹窗，保留逐次范围校验与审计。</summary>
internal sealed class ExternalMcpAuthorizer(string projectDirectory, IReadOnlySet<StudioXMcpPermission> grants,
    bool explicitDataDirectory) : IStudioXMcpAuthorizer
{
    private readonly string project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory));
    private readonly string? binding = AgentAccessService.ProjectBinding(projectDirectory);

    // 仅解释宿主启动参数。拒绝数值、通配符及拼错的权限，工具调用不能在会话中提权。
    internal static IReadOnlySet<StudioXMcpPermission> ParseGrants(ref string[] args)
    {
        var allowed = new HashSet<StudioXMcpPermission>();
        if (args.Length > 0 && args[^1].StartsWith("--allow=", StringComparison.Ordinal))
        {
            foreach (var name in args[^1][8..].Split(','))
            {
                if (!Enum.TryParse<StudioXMcpPermission>(name, true, out var permission) ||
                    !name.Equals(Enum.GetName(permission), StringComparison.OrdinalIgnoreCase) || !allowed.Add(permission))

                {
                    throw new StudioXException("MCP_PERMISSION", "未知或重复的 MCP 权限。可用名称：" + string.Join(", ", Enum.GetNames<StudioXMcpPermission>()));
                }
            }
            args = args[..^1];
        }
        if (args.Length > 2 || args.Any(a => a.StartsWith("--", StringComparison.Ordinal)))

        {
            throw new StudioXException("MCP_PERMISSION", "权限参数须位于末尾，例如 --allow=Build,FileWrite。");
        }
        return allowed;
    }

    public Task<bool> ApproveAsync(StudioXMcpApprovalRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // 仅绑定工程的 stdio 会话不能自动读写用户的全局 IP 库。指定数据目录时只使用该目录的库。
        // 会话只能授权启动时绑定的工程；具体路径、文件哈希、设备和发送参数仍由工具核验。
        var library = request.Permission is StudioXMcpPermission.IpLibraryRead or StudioXMcpPermission.IpLibraryWrite;
        var allowed = (!library || explicitDataDirectory) && grants.Contains(request.Permission) &&
            binding != null && binding == AgentAccessService.ProjectBinding(project) &&
            Path.IsPathFullyQualified(request.Project) &&
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Project)).Equals(project, StringComparison.OrdinalIgnoreCase);
        // stdout 属于 MCP 协议；审计只能进入 stderr，避免破坏 JSON-RPC 帧。
        Console.Error.WriteLine($"MCP_SESSION_{(allowed ? "AUTHORIZED" : "DENIED")} {request.Permission} {request.Tool}");
        return Task.FromResult(allowed);
    }
}
