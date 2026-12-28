namespace StudioX.Application.Mcp;

using StudioX.Foundation;

/// <summary>会话期间固定目录身份。普通保存可替换工程清单，但同名工程不能接收旧授权或编辑计划。</summary>
internal sealed class McpProjectBinding(string project)
{
    private readonly string? identity = AgentAccessService.ProjectBinding(project);
    internal bool IsFor(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(project))
        .Equals(root, StringComparison.OrdinalIgnoreCase);

    internal void RequireCurrent()
    {
        if (identity != AgentAccessService.ProjectBinding(project))

        {
            throw new StudioXException("MCP_PROJECT_CHANGED", "绑定工程目录已被替换或不可用。请重新打开工程并建立新的 MCP 会话。");
        }
    }
}
