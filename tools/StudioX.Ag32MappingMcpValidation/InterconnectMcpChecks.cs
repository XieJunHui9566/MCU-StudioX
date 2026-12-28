using System.Text.Json;
using StudioX.Application;
using StudioX.Application.Mcp;
using StudioX.Engine;
using StudioX.Packages;

internal static class InterconnectMcpChecks
{
    // 只替换云端模型，保留内置 Agent 的工具发现、转发、结果压缩及工作区进度通知。
    private sealed class ScriptedAgent : IAiAgentTransport, IProgress<AiAgentProgress>
    {
        private int round;
        public bool Applied
        {
            get; private set;
        }
        public void Report(AiAgentProgress update)
        {
            if (update.Kind == AiAgentProgressKind.ToolCallCompleted && update.ToolName == "ag32_interconnect_apply")

            {
                Applied = update.Text == "logic/pins.ve";
            }
        }

        public Task<AiChatResponse> CompleteAsync(AiSettings settings, AiChatRequest request, CancellationToken token = default)
        {
            JsonElement Last() => JsonSerializer.Deserialize<JsonElement>(request.Messages.Last(m => m.Role == "tool").Content!);
            AiChatResponse Tool(string name, object args) =>
                new(null, [new("canvas-" + round, name, JsonSerializer.Serialize(args))], "tool_calls", "offline");
            AiChatResponse Invoke(string name, object arguments) => Tool(AiToolCatalog.CallName, new
            {
                name,
                arguments
            });
            AiChatResponse response = ++round switch
            {
                1 => Tool(AiToolCatalog.SearchName, new { query = "连连看" }),
                2 when Last().GetProperty("tools").GetArrayLength() >= 5 => Invoke("ag32_interconnect_read", new { }),
                3 => Invoke("ag32_interconnect_preview", new
                {
                    expected_revision = Last().GetProperty("revision").GetString(),
                    changes_json = """{"upsert":[{"name":"regs","map":{"words":{"0":{"access":"WO"}}}}]}"""
                }),
                4 => Invoke("ag32_interconnect_apply", new { preview_id = Last().GetProperty("previewId").GetString() }),
                5 when Last().GetProperty("applied").GetBoolean() => new("已应用", [], "stop", "offline"),
                _ => throw new InvalidOperationException("Unexpected Agent response " + Last())
            };
            return Task.FromResult(response);
        }
    }

    private sealed class Approval : IStudioXMcpAuthorizer
    {
        public bool Allow;
        public Action? During;
        public List<StudioXMcpApprovalRequest> Calls { get; } = [];
        public Task<bool> ApproveAsync(StudioXMcpApprovalRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add(request);
            During?.Invoke();
            return Task.FromResult(Allow && request.Tool is "ag32_interconnect_apply" or "ag32_ip_self_test");
        }
    }

    internal static async Task RunAsync(string runtime, string archive, string directory)
    {
        var output = Path.GetFullPath(directory);
        if (Directory.Exists(output))
        {
            throw new IOException("Use an isolated new directory.");
        }
        var root = Path.Combine(output, "互联验证");
        await using var services = new WorkbenchService(runtime, Path.Combine(output, "data"));
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "mcp_ip", root, enableAg32Logic: true);
        var authorizer = new Approval();
        var dirty = false;
        var ve = Path.Combine(root, "logic/pins.ve");
        var rtl = Path.Combine(root, "logic/user_logic.v");
        var before = (File.ReadAllText(ve), File.ReadAllText(rtl));
        await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, root, authorizer,
            () => Task.FromResult(dirty), includePlugins: false));
        var definitions = await session.ListToolsAsync();
        var search = new AiToolCatalog(definitions).Search("连连看");
        foreach (var tool in new[] { "ag32_ip_catalog", "ag32_interconnect_read", "ag32_interconnect_preview",
                     "ag32_interconnect_apply", "ag32_ip_self_test" })

        {
            Check(definitions.Count(t => t.Name == tool) == 1 && search.Contains(tool), "discover " + tool);
        }
        var catalog = await Call("ag32_ip_catalog", new
        {
        });
        Check(catalog.GetProperty("packages").GetArrayLength() >= 19, "all bundled packages");
        foreach (var id in new[] { "frame_router", "registers" })
        {
            var manifest = (await Call("ag32_ip_catalog", new
            {
                id
            })).GetProperty("manifest");
            Check(manifest.GetProperty("id").GetString() == id, "catalog detail " + id);
        }
        var rev = (await Call("ag32_interconnect_read", new
        {
        })).GetProperty("revision").GetString()!;
        Task<JsonElement> Preview(string changes, string? error = null) =>
            Call("ag32_interconnect_preview", new
            {
                expected_revision = rev,
                changes_json = changes
            }, error);
        const string invalid = "AG32_INTERCONNECT_INPUT";
        const string stale = "AG32_INTERCONNECT_STALE";
        await Preview("""{"upsert":[{"name":"x","id":"sync","verilog":"raw"}]}""", invalid);
        await Preview("""{"upsert":[null]}""", invalid);
        await Preview("""{"upsert":[{"name":"regs","id":"registers","map":{"words":{"0":{"access":"RO,WO"}}}}]}""", invalid);
        await Preview("""{"upsert":[],"upsert":[]}""", invalid);
        await Preview("""{"upsert":[{"name":"bank","id":"registers","parameters":{"WORDS":17}}]}""", "AG32_SOFT_IP");
        await Preview("""{"example":"interlock","upsert":[{"name":"guard","inputs":{"stop0":"guard.fault"}}]}""", "AG32_SOFT_IP");
        await Call("ag32_interconnect_preview", new
        {
            expected_revision = "bad",
            changes_json = "{}"
        }, stale);
        var board = await Preview("""{"example":"interlock","upsert":[{"name":"guard","parameters":{"DEAD":7}}]}""");
        string PreviewId(JsonElement result) => result.GetProperty("previewId").GetString()!;
        var id1 = PreviewId(board);
        Check(board.GetProperty("summary").GetProperty("unboundCount").GetInt32() == 13, "missing physical pads");
        var draft = await Call("ag32_interconnect_read", new
        {
            preview_id = id1
        });
        Check(draft.GetProperty("items")[4].GetProperty("parameters").GetProperty("DEAD").GetInt32() == 7 &&
            !draft.ToString().Contains("endmodule") && authorizer.Calls.Count == 0, "preview without writes or RTL leakage");
        await using (var other = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, root, authorizer, includePlugins: false)))
        {
            var response = await other.CallToolAsync("ag32_interconnect_apply", JsonSerializer.Serialize(new
            {
                preview_id = id1
            }));
            Check(response.Contains(stale), "foreign session cannot consume preview");
        }
        Task<JsonElement> Apply(string id, string? error = null) => Call("ag32_interconnect_apply", new
        {
            preview_id = id
        }, error);
        await Apply(id1, "MCP_APPROVAL_DENIED");
        Check(authorizer.Calls.Single().Permission == StudioXMcpPermission.FileWrite, "apply permission");
        dirty = true;
        await Apply(id1, "MCP_UNSAVED_FILES");
        dirty = false;
        authorizer.Allow = true;
        var test = await Call("ag32_ip_self_test", new
        {
            name = "guard",
            preview_id = id1
        });
        Check(test.GetProperty("passed").GetBoolean() && authorizer.Calls.Last().Permission == StudioXMcpPermission.Build,
            "preview uses isolated RTL self-test");
        authorizer.During = () => File.AppendAllText(rtl, "\n// edited during approval\n");
        await Apply(id1, stale);
        authorizer.During = null;
        Check(File.ReadAllText(ve) == before.Item1 && File.ReadAllText(rtl).Contains("edited during approval"),
            "concurrent changes survive");
        File.WriteAllText(rtl, before.Item2);
        var wiring = await Preview("""
            {"upsert":[{"name":"regs","id":"registers","parameters":{"WORDS":4},"map":{"words":{"0":{"offset":64,"access":"RW"}}}},
             {"name":"sync1","id":"sync","source":"MCU","target":"local","parameters":{"STAGES":3}},
             {"name":"event1","id":"edge","source":"sync1.out","target":"status.0"},
             {"name":"io","id":"register_port","inputs":{"sample":"zero"},"outputs":{"pins":"gpio"},"windowOffset":256}],
             "connect":[{"port":"manualCommand","direction":"INPUT","width":3,"gpio":"auto","initial":3}]}
            """);
        await Apply(id1, stale);
        Check((File.ReadAllText(ve), File.ReadAllText(rtl)) == before, "no writes before approval");
        var id2 = PreviewId(wiring);
        var result = await Apply(id2);
        Check(result.GetProperty("applied").GetBoolean() && result.GetProperty("path").GetString() == "logic/pins.ve",
            "apply emits Agent workspace event");
        await Apply(id2, stale);
        var current = await Call("ag32_interconnect_read", new
        {
        });
        Check(current.GetProperty("items")[0].GetProperty("map").GetProperty("words")
            .GetProperty("0").GetProperty("offset").GetInt32() == 64, "auto-allocation preserves the custom address");
        Check(current.GetProperty("revision").GetString() != rev && current.GetProperty("total").GetInt32() == 4 &&
            !current.GetProperty("needsIpRefresh").GetBoolean(), "read back applied canvas");
        await Preview("""{"remove":["io"]}""", stale);
        rev = current.GetProperty("revision").GetString()!;
        var registers = await Call("ag32_interconnect_read", new
        {
            view = "registers"
        });
        var links = await Call("ag32_interconnect_read", new
        {
            view = "links"
        });
        Check(registers.ToString().Contains("60010100") && links.ToString().Contains("manualCommand") &&
            File.ReadAllText(Path.Combine(root, Ag32SystemSupport.HeaderPath)).Contains("SX_io_BASE") &&
            File.ReadAllText(rtl).Contains("manualCommand"), "register base, generated C, Verilog and GPIO agree");
        await Preview("""{"example":"interlock"}""", invalid);
        var clone = await Preview("""{"upsert":[{"name":"copy1","cloneFrom":"io","inputs":{"sample":"zero"}}]}""");
        Check(clone.GetProperty("added")[0].GetString() == "copy1", "clone saved package into a distinct AHB window");
        var changed = await Preview("""{"disconnect":["manualCommand"],"remove":["io"],"upsert":[{"name":"sync1","parameters":{"STAGES":2}}]}""");
        await Apply(PreviewId(changed));
        var final = await Call("ag32_interconnect_read", new
        {
            view = "links"
        });
        Check(!final.ToString().Contains("manualCommand") && final.ToString().Contains("ip_sync1_in") &&
            File.ReadAllText(rtl).Contains("manualCommand"), "disconnect keeps the user declaration and unrelated links");
        var agent = new ScriptedAgent();
        var reply = await new AiAgentService(agent, new(), session).SendAsync(root, "使用连连看修改寄存器权限", progress: agent);
        var saved = await services.Ag32PinPlanning.ReadAsync(root);
        Check(reply.Text == "已应用" && agent.Applied, "built-in Agent forwards MCP and publishes workspace update");
        Check(saved.Interconnect!.Ips.Single(i => i.Name == "regs").Map![0] == new Ag32AhbWord(64, Ag32AhbAccess.WO),
            "permission-only edit keeps register offset");

        async Task<JsonElement> Call(string name, object args, string? error = null)
        {
            var response = await session.CallToolAsync(name, JsonSerializer.Serialize(args));
            var value = JsonSerializer.Deserialize<JsonElement>(response);
            if (error == null ? value.TryGetProperty("error", out _) :
                !value.TryGetProperty("code", out var code) || code.GetString() != error)

            {
                throw new InvalidOperationException($"{name} expected {error ?? "success"}, received {response}");
            }
            return value;
        }

        static void Check(bool result, string name)
        {
            if (!result)
            {
                throw new InvalidOperationException(name);
            }
            Console.WriteLine("PASS " + name);
        }
    }
}
