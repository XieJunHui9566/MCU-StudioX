namespace StudioX.Application.Mcp;

/// <summary>一次 MCP 调用的文本及独立图像块；错误文本由会话层转换为可修复诊断。</summary>
public sealed record StudioXMcpToolResult(string Text, IReadOnlyList<StudioXMcpImage> Images)
{
    // 只接受 MCP 的 isError 或宿主自身的调用失败，不把普通文件里的 JSON 当作控制信号。
    internal string? FailureCode
    {
        get; init;
    }
}
