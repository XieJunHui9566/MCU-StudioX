using System.Text.Json;
using StudioX.Application;
using StudioX.Application.Mcp;

internal static class AgentBatchChecks
{
    public static async Task RunAsync(string project, string root, Action<bool, string> check)
    {
        await using var services = new WorkbenchService(Path.Combine(root, "batch-runtime"), Path.Combine(root, "batch-data"));
        Directory.CreateDirectory(Path.Combine(project, "src"));
        foreach (var steer in new[] { false, true })
        {
            var queue = new AiAgentSteeringQueue();
            var authorizer = new DuringFirstCall(steer ? queue : null);
            await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, project,
                authorizer, includePlugins: false));
            var transport = new Batch();
            var reply = await new AiAgentService(transport, new(), session).SendAsync(project, "处理两个新文件", steering: queue);
            var receipts = reply.History[^1].ProtocolMessages!.Where(m => m.Role == "tool").ToArray();
            check(receipts.Select(m => m.ToolCallId).SequenceEqual(["first", "second"]) &&
                receipts[1].Content!.Contains("AI_TOOL_SKIPPED") && authorizer.Calls == 1 &&
                !File.Exists(Path.Combine(project, "src/second.c")),
                "unstarted writes are skipped with paired receipts after " + (steer ? "steering" : "denial"));
            if (steer)

            {
                check(File.Exists(Path.Combine(project, "src/first.c")) && transport.Last?.Messages[^1].Content == "后续不要再写" &&
                                    receipts[1].Content!.Contains("AI_STEERING"), "in-flight result survives steering and latest instruction reaches model");
            }
            else

            {
                check(!File.Exists(Path.Combine(project, "src/first.c")) && receipts[1].Content!.Contains("MCP_APPROVAL_DENIED"),
                                    "approval denial cancels remaining batch before their prompts");
            }
        }
    }

    private sealed class DuringFirstCall(AiAgentSteeringQueue? queue) : IStudioXMcpAuthorizer
    {
        internal int Calls
        {
            get; private set;
        }
        public Task<bool> ApproveAsync(StudioXMcpApprovalRequest request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(Calls > 1 || queue?.TryEnqueue("后续不要再写") == true);
        }
    }

    private sealed class Batch : IAiAgentTransport
    {
        internal AiChatRequest? Last
        {
            get; private set;
        }
        public Task<AiChatResponse> CompleteAsync(AiSettings settings, AiChatRequest request, CancellationToken token = default)
        {
            var initial = Last == null;
            Last = request;
            if (!initial)
            {
                return Task.FromResult(new AiChatResponse("已停止。", [], "stop", null));
            }
            static AiToolCall Create(string id) => new(id, "studiox_tool_call", JsonSerializer.Serialize(new
            {
                name = "project_create_file",
                arguments = new
                {
                    path = $"src/{id}.c",
                    content = $"int {id};"
                }
            }));
            return Task.FromResult(new AiChatResponse(null, [Create("first"), Create("second")], "tool_calls", null));
        }
    }
}
