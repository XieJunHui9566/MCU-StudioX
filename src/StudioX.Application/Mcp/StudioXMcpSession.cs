namespace StudioX.Application.Mcp;

using System.IO.Pipelines;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using StudioX.Application.Skills;
using StudioX.Engine;

/// <summary>内置 Agent 通过真实 MCP 客户端发现并调用同进程的 MCP 服务端。</summary>
public sealed class StudioXMcpSession : IAsyncDisposable
{
    private readonly McpServer server;
    private readonly McpClient client;
    private readonly StudioXMcpTools tools;
    private readonly Task serverLoop;

    private StudioXMcpSession(McpServer server, McpClient client, StudioXMcpTools tools, Task serverLoop)
    {
        this.server = server;
        this.client = client;
        this.tools = tools;
        this.serverLoop = serverLoop;
    }

    public string Project => tools.Project;
    internal void RequireCurrentProject() => tools.RequireCurrentProject();

    /// <summary>内置 Agent 的提示目录与 MCP 工具使用同一工程技能设置。</summary>
    public AgentSkillDiscovery DiscoverSkills() => tools.Services.AiSkills.Discover(Project);

    internal Task<string?> ReadPackGuideAsync(ProjectManifest project, CancellationToken token) =>
        tools.Services.AiPackGuides.ReadAsync(project, token);

    public static async Task<StudioXMcpSession> CreateAsync(StudioXMcpTools tools,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(tools);
        try
        {
            await tools.InitializePluginsAsync(token).ConfigureAwait(false);
        }
        catch
        {
            await tools.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        Pipe clientToServer = new();
        Pipe serverToClient = new();
        var server = McpServer.Create(
            new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream()),
            new McpServerOptions { ToolCollection = [.. tools.CreateToolCollection()] });
        var serverLoop = server.RunAsync();
        try
        {
            var client = await McpClient.CreateAsync(
                new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()),
                cancellationToken: token).ConfigureAwait(false);
            return new StudioXMcpSession(server, client, tools, serverLoop);
        }
        catch (Exception initializationError)
        {
            var cleanupErrors = await CleanupFailedCreationAsync(initializationError,
                () => server.DisposeAsync(), () => tools.DisposeAsync()).ConfigureAwait(false);
            if (cleanupErrors is not null)
            {
                throw cleanupErrors;
            }
            // 清理成功时保留初始化异常原来的类型与堆栈，取消仍由调用方按取消处理。
            throw;
        }
    }

    /// <summary>初始化失败后分别释放每个所有者；清理错误不能阻止后续释放或覆盖原始诊断。</summary>
    private static async Task<AggregateException?> CleanupFailedCreationAsync(Exception initializationError,
        Func<ValueTask> disposeServer, Func<ValueTask> disposeTools)
    {
        List<Exception> errors = [initializationError];
        try
        {
            await disposeServer().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            errors.Add(error);
        }
        try
        {
            await disposeTools().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            errors.Add(error);
        }
        return errors.Count > 1
            ? new AggregateException("MCP 会话初始化失败；清理期间也发生错误。", errors)
            : null;
    }

    public async Task<IReadOnlyList<AiToolDefinition>> ListToolsAsync(CancellationToken token = default)
    {
        var listed = await client.ListToolsAsync(cancellationToken: token).ConfigureAwait(false);
        return listed.OrderBy(item => item.ProtocolTool.Name, StringComparer.Ordinal)
            .Select(item => new AiToolDefinition(item.ProtocolTool.Name,
            item.ProtocolTool.Description ?? "", item.ProtocolTool.InputSchema.GetRawText())).ToArray();
    }

    public async Task<string> CallToolAsync(string name, string argumentsJson,
        CancellationToken token = default) =>
        (await CallToolDetailedAsync(name, argumentsJson, token).ConfigureAwait(false)).Text;

    public async Task<StudioXMcpToolResult> CallToolDetailedAsync(string name, string argumentsJson,
        CancellationToken token = default)
    {
        Dictionary<string, object?>? arguments;
        try
        {
            arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(argumentsJson);
        }
        catch (JsonException)
        {
            arguments = null;
        }
        if (arguments is null)
        {
            return new(JsonSerializer.Serialize(new
            {
                error = "MCP_ARGUMENTS: 工具参数必须是 JSON 对象。",
                code = "MCP_ARGUMENTS",
                message = "工具参数必须是 JSON 对象。"
            }), [])
            {
                FailureCode = "MCP_ARGUMENTS"
            };
        }
        var result = await client.CallToolAsync(name, arguments, cancellationToken: token)
            .ConfigureAwait(false);
        var content = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(item => item.Text));
        if (result.IsError != true)
        {
            var images = result.Content.OfType<ImageContentBlock>()
                .Where(image => image.MimeType is "image/png" or "image/jpeg")
                .Select(image => new StudioXMcpImage(image.MimeType, image.DecodedData.ToArray()))
                .ToArray();
            return new(content, images);
        }
        var match = Regex.Match(content,
            "^(?:An error occurred invoking '[^'\\r\\n]{1,100}': )?(?<code>[A-Z][A-Z0-9_]{1,63}): (?<message>[^\\r\\n]{1,600})$",
            RegexOptions.CultureInvariant);
        return match.Success
            ? new(JsonSerializer.Serialize(new
            {
                error = match.Groups["code"].Value + ": " + match.Groups["message"].Value,
                code = match.Groups["code"].Value,
                message = match.Groups["message"].Value
            }), [])
            {
                FailureCode = match.Groups["code"].Value
            }
            : new(JsonSerializer.Serialize(new
            {
                error = content
            }), [])
            {
                FailureCode = "MCP_TOOL_ERROR"
            };
    }

    public async ValueTask DisposeAsync()
    {
        List<Exception> errors = [];
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
        try
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
        try
        {
            await tools.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
        try
        {
            await serverLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
        if (errors.Count > 0)
        {
            throw new AggregateException("MCP 会话清理失败。", errors);
        }
    }
}
