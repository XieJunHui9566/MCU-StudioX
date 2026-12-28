using System.Text.Json;
using StudioX.Application;
using StudioX.Application.Editing;
using StudioX.Application.Mcp;

internal static class McpAccessLifecycleChecks
{
    internal static async Task RunAsync(WorkbenchService services, string fixture, string root, Action<bool, string> check)
    {
        var project = Path.Combine(root, "access-project");
        var examples = Path.Combine(root, "access-examples");
        Directory.CreateDirectory(Path.Combine(project, ".studiox"));
        Directory.CreateDirectory(Path.Combine(project, "src"));
        File.Copy(Path.Combine(fixture, ".studiox/project.json"), Path.Combine(project, ".studiox/project.json"));
        Directory.CreateDirectory(examples);
        File.WriteAllText(Path.Combine(examples, "test.c"), "int original;");
        void ReplaceExamples(string backup)
        {
            Directory.Move(examples, Path.Combine(root, backup));
            Directory.CreateDirectory(examples);
            File.WriteAllText(Path.Combine(examples, "test.c"), "int replacement;");
        }

        var approval = new Approval();
        var editor = new AgentEditorSession(services, project, new NoEditor(), approval);
        var dirty = false;
        await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, project, approval,
            () => Task.FromResult(dirty), includePlugins: false, agentEditor: editor));
        Task<string> Call(string name, object args) => session.CallToolAsync(name, JsonSerializer.Serialize(args));
        Task<string> Open() => Call("external_project_open", new
        {
            directory = examples
        });
        Task<string> Read(string rootId) => Call("external_project_read_file", new
        {
            rootId,
            path = "test.c"
        });
        static string Id(string text) => JsonSerializer.Deserialize<JsonElement>(text).GetProperty("rootId").GetString()!;
        static bool Denied(string text) => text.Contains("MCP_EXTERNAL_GRANT") && !text.Contains("replacement");

        approval.OnApprove = () => ReplaceExamples("prior-examples");
        check(Denied(await Open()), "external directory changed during approval receives no grant");
        var first = Id(await Open());
        check((await Read(first)).Contains("replacement"), "a fresh approval can access the replacement");
        ReplaceExamples("second-examples");
        check(Denied(await Read(first)) && !(await Call("external_project_roots", new
        {
        })).Contains(first),
            "a directory replaced at the same path invalidates the old rootId");
        var second = Id(await Open());
        check(first != second && approval.Count == 3, "a new directory requires a fresh approval and rootId");
        editor.RevokeExternalAccess();
        check(Denied(await Read(second)), "downgrading the desktop mode revokes prior grants");
        approval.OnApprove = editor.RevokeExternalAccess;
        check(Denied(await Open()), "an in-flight authorization cannot survive a downgrade");
        for (var i = 0; i < 84; i++)
        {
            File.WriteAllText(Path.Combine(examples, $"src{i}.h"), "");
        }
        var third = Id(await Open());
        var page = await Call("external_project_list_files", new
        {
            rootId = third
        });
        var cursor = JsonSerializer.Deserialize<JsonElement>(page).GetProperty("nextCursor").GetString();
        var closed = await Call("external_project_close", new
        {
            rootId = third
        });
        check(cursor != null && closed.Contains("\"revoked\":true") &&
            Denied(await Call("external_project_list_files", new
            {
                rootId = third,
                cursor
            })) &&
            (await Call("external_project_close", new
            {
                rootId = third
            })).Contains("\"revoked\":false"),
            "revocation retires the external cursor and repeating it is harmless");
        var fourth = Id(await Open());
        check((await Call("external_project_list_files", new
        {
            rootId = fourth,
            cursor
        })).Contains("MCP_EXTERNAL_CURSOR"),
            "reopening a closed grant cannot reuse its cursor");

        approval.OnApprove = () => dirty = true;
        check((await Call("project_create_directory", new
        {
            path = "src/newdir"
        })).Contains("MCP_UNSAVED_FILES") &&
            !Directory.Exists(Path.Combine(project, "src/newdir")), "dirty editor during approval blocks directory creation");
        dirty = false;
        editor.RecordValidation(true, false);
        check((await Call("project_create_file", new
        {
            path = "src/new.c",
            content = "int changed;"
        })).Contains("\"created\":true") &&
            editor.ValidationStatus.Contains("过期"), "a direct write invalidates editor evidence before file watcher delivery");
        approval.OnApprove = () =>
        {
            var state = Path.Combine(project, ".studiox");
            var original = Path.Combine(root, "saved-state");
            Directory.Move(state, original);
            Directory.CreateDirectory(state);
            File.Copy(Path.Combine(original, "project.json"), Path.Combine(state, "project.json"));
        };
        check((await Call("project_create_file", new
        {
            path = "src/test.c",
            content = "int a;"
        })).Contains("MCP_PROJECT_CHANGED") &&
            !File.Exists(Path.Combine(project, "src/test.c")), "an approval cannot cross a project replacement");
        check((await Call("hardware_context", new
        {
        })).Contains("MCP_PROJECT_CHANGED") &&
            (await Read(fourth)).Contains("MCP_PROJECT_CHANGED"), "stale sessions cannot read project or external data");
    }

    private sealed class Approval : IStudioXMcpAuthorizer
    {
        public int Count
        {
            get; private set;
        }
        public Action? OnApprove
        {
            get; set;
        }
        public Task<bool> ApproveAsync(StudioXMcpApprovalRequest request, CancellationToken token)
        {
            Count++;
            OnApprove?.Invoke();
            OnApprove = null;
            return Task.FromResult(true);
        }
    }

    private sealed class NoEditor : IAgentEditorAccess
    {
        public Task<AgentEditorSnapshot> SnapshotAsync(CancellationToken token) => throw new NotSupportedException();
        public Task PresentAsync(AgentEditPlan plan, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkspaceFileChange>> SelectedAsync(AgentEditPlan plan, CancellationToken token) => throw new NotSupportedException();
        public Task ApplyAsync(IReadOnlyList<WorkspaceFileChange> changes, CancellationToken token) => throw new NotSupportedException();
        public Task SaveAsync(IReadOnlyList<WorkspaceBufferSnapshot> snapshots, CancellationToken token) => throw new NotSupportedException();
    }
}
