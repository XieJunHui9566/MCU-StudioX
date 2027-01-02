namespace StudioX.Application;

/// <summary>一轮 API 请求的数据；工具结果和临时图像由会话协调层提供。</summary>
public sealed record AiChatRequest(IReadOnlyList<AiChatMessage> Messages,
    IReadOnlyList<AiToolDefinition>? Tools = null, IReadOnlyList<AiRequestImage>? Images = null)
{
    // 仅用于需要短响应的独立请求，普通对话保持原来的服务端默认值。
    internal int? MaxTokens
    {
        get; init;
    }
}
