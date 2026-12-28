using System.Security.Cryptography;
using System.Text.Json;
using StudioX.Application;
using StudioX.Application.Mcp;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

/// <summary>只模拟模型回复。校验、授权、源文件修改及前后两次编译均走实际服务。</summary>
internal static class AgentRecoveryChecks
{
    public static async Task RunAsync(WorkbenchService services, string project)
    {
        var auth = new Grants();
        var dirty = false;
        await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, project, auth,
            () => Task.FromResult(dirty), includePlugins: false));
        var path = Path.Combine(project, "src/main.c");
        var good = await File.ReadAllBytesAsync(path);
        const string error = "void broken(void) { missing_variable = 1; }";
        await File.AppendAllTextAsync(path, "\n" + error + "\n");
        var broken = await File.ReadAllBytesAsync(path);
        var script = new Repair(Convert.ToHexString(SHA256.HashData(broken)), error);
        var agent = new AiAgentService(script, new AiSettings(), session);
        await agent.SendAsync(project, "验证并修正编译错误。");
        Check(script.Rechecked && auth.Builds == 2, "单次失败、一次补丁和一次经授权的自动复验");
        var changed = await File.ReadAllBytesAsync(path);
        Check(changed.Length == good.Length + 2 && changed.AsSpan(0, good.Length).SequenceEqual(good), "保留 BOM 及非目标源码字节");
        async Task<string> LatestAsync()
        {
            using var list = JsonDocument.Parse(await session.CallToolAsync("project_checkpoint_list", "{}"));
            return list.RootElement.GetProperty("checkpoints")[0].GetProperty("id").GetString()!;
        }
        Task<string> Restore(string id) => session.CallToolAsync("project_checkpoint_restore", JsonSerializer.Serialize(new
        {
            id
        }));
        var id = await LatestAsync();
        Check((await Restore(id)).Contains("MCP_APPROVAL_DENIED"), "工程文件写权限不包含检查点恢复");
        auth.Restore = true;
        dirty = true;
        Check((await Restore(id)).Contains("MCP_UNSAVED_FILES"), "脏缓冲区拒绝恢复");
        dirty = false;
        await File.AppendAllTextAsync(path, "// keep this edit");
        Check((await Restore(id)).Contains("CHECKPOINT_CONFLICT") && (await File.ReadAllTextAsync(path)).EndsWith("// keep this edit"),
            "检查点不覆盖用户后续修改");
        await File.WriteAllBytesAsync(path, changed);
        Check((await Restore(id)).Contains("\"restored\":true") && (await File.ReadAllBytesAsync(path)).SequenceEqual(broken),
            "恢复原始字节");
        Check((await Restore(id)).Contains("CHECKPOINT_MISSING"), "已恢复的检查点禁止重放");
        var creation = await session.CallToolAsync("project_create_file", """{"path":"src/agent_check.c","content":"int check;\n"}""");
        var created = Path.Combine(project, "src/agent_check.c");
        Check(creation.Contains("\"created\":true") && File.Exists(created), "新文件按完整内容发布");
        var createId = await LatestAsync();
        await using var other = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, project, auth, includePlugins: false));
        Check((await other.CallToolAsync("project_checkpoint_restore", JsonSerializer.Serialize(new
        {
            id = createId
        }))).Contains("CHECKPOINT_MISSING"),
            "同一工程不同会话不可复用检查点");
        var state = Path.Combine(project, ".studiox");
        var previous = Path.Combine(project, ".studiox-previous");
        Directory.Move(state, previous);
        Directory.CreateDirectory(state);
        File.Copy(Path.Combine(previous, "project.json"), Path.Combine(state, "project.json"));
        Check((await Restore(createId)).Contains("MCP_PROJECT_CHANGED") && File.Exists(created),
            "同路径、相同清单的替代工程不可恢复旧检查点");
        Directory.Move(state, Path.Combine(project, ".studiox-replacement"));
        Directory.Move(previous, state);
        Check((await Restore(createId)).Contains("\"restored\":true") && !File.Exists(created), "撤回未被改动的新文件");
    }

    public static async Task CheckSettingsAsync(WorkbenchService services, string rtl, HdlSimulationSettings settings)
    {
        await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, rtl,
            new Grants { Restore = true }, includePlugins: false));
        var buildFile = Path.Combine(rtl, Ag32NativeBuildSettings.RelativePath);
        var simFile = Path.Combine(rtl, HdlSimulationSettings.RelativePath);
        var original = await File.ReadAllBytesAsync(simFile);
        var buildOriginal = File.Exists(buildFile) ? await File.ReadAllBytesAsync(buildFile) : null;
        var next = new Ag32NativeBuildSettings(1, ["logic/user_logic.v", "logic/verify.v"], ["logic"], ["AGENT_TEST=1"], []);
        var args = JsonSerializer.Serialize(new
        {
            build_json = JsonSerializer.Serialize(next, JsonStore.Options),
            simulation_json = JsonSerializer.Serialize(settings with
            {
                DurationNanoseconds = 120
            }, JsonStore.Options)
        });
        Task<string> Write() => session.CallToolAsync("ag32_logic_workflow_settings", args);
        async Task<JsonElement> List() => JsonSerializer.Deserialize<JsonElement>(
            await session.CallToolAsync("project_checkpoint_list", "{}")).GetProperty("checkpoints");
        bool Unchanged() => (buildOriginal == null ? !File.Exists(buildFile) : File.ReadAllBytes(buildFile).SequenceEqual(buildOriginal))
            && File.ReadAllBytes(simFile).SequenceEqual(original);
        using (services.Builds.AcquireMaintenance())

        {
            Check((await Write()).Contains("BUILD_BUSY") && Unchanged(), "工程维护期间拒绝写入配置");
        }
        using (File.Open(simFile, FileMode.Open, FileAccess.Read, FileShare.Read))

        {
            Check((await Write()).Contains("\"error\"") && Unchanged() && (await List()).GetArrayLength() == 0,
                            "第二份配置被占用时补偿第一份，不留下部分检查点");
        }
        Check((await Write()).Contains("\"changed\":true") && (await List())[0].GetProperty("fileCount").GetInt32() == 2,
            "两份配置只创建一组检查点");
        Check((await Write()).Contains("\"changed\":false") && (await List()).GetArrayLength() == 1,
            "重复配置不消耗检查点或触发复验");
        var id = (await List())[0].GetProperty("id").GetString();
        var restore = await session.CallToolAsync("project_checkpoint_restore", JsonSerializer.Serialize(new
        {
            id
        }));
        Check(restore.Contains("\"restored\":true") && Unchanged(), "成组恢复构建与仿真配置原始字节");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok)
        {
            throw new InvalidOperationException(message);
        }
        Console.WriteLine("PASS " + message);
    }

    private sealed class Grants : IStudioXMcpAuthorizer
    {
        public int Builds;
        public bool Restore;
        public Task<bool> ApproveAsync(StudioXMcpApprovalRequest request, CancellationToken token)
        {
            if (request.Permission == StudioXMcpPermission.Build)
            {
                Builds++;
            }
            return Task.FromResult(request.Permission is StudioXMcpPermission.FileWrite or StudioXMcpPermission.Build ||
                request.Permission == StudioXMcpPermission.CheckpointRestore && Restore);
        }
    }

    private sealed class Repair(string hash, string oldText) : IAiAgentTransport
    {
        private int round;
        public bool Rechecked
        {
            get; private set;
        }
        public Task<AiChatResponse> CompleteAsync(AiSettings settings, AiChatRequest request, CancellationToken token = default)
        {
            if (++round == 1)
            {
                Check(request.Tools!.Any(t => t.Name == "hardware_context") && request.Tools!.Any(t => t.Name == "project_verify"),
                    "硬件上下文与验证直接进入 Agent 工具目录");
                return Task.FromResult(new AiChatResponse(null, [new AiToolCall("verify", "project_verify", "{}")], "tool_calls", null));
            }
            var text = request.Messages.Last(m => m.Role == "tool").Content!;
            using var json = JsonDocument.Parse(text);
            if (round == 2)
            {
                Check(json.RootElement.GetProperty("status").GetString() == "failed" && text.Contains("missing_variable"),
                    "模型收到真实构建错误");
                var build = json.RootElement.GetProperty("build");
                Check(!build.TryGetProperty("log", out _) && File.Exists(build.GetProperty("LogPath").GetString()),
                    "模型收到结构化诊断和可用日志路径，省略构建原文");
                var args = JsonSerializer.Serialize(new
                {
                    path = "src/main.c",
                    originalSha256 = hash,
                    hunks = new[] { new { oldText, newText = "" } }
                });
                return Task.FromResult(new AiChatResponse(null, [
                    new AiToolCall("fix", "project_patch_file", args),
                    new AiToolCall("read", "project_read_file", """{"path":"src/main.c"}""")
                ], "tool_calls", null));
            }
            Check(!json.RootElement.TryGetProperty("automaticVerification", out _) && !text.Contains("missing_variable") &&
                request.Messages[^1].ToolCallId == "read", "修复后的只读调用保持独立回执");
            using var written = JsonDocument.Parse(request.Messages.Single(m => m.ToolCallId == "fix").Content!);
            if (!written.RootElement.TryGetProperty("automaticVerification", out var result))

            {
                throw new InvalidOperationException("缺少复验回执：" + text[..Math.Min(400, text.Length)]);
            }
            Rechecked = result.GetProperty("status").GetString() == "passed";
            return Task.FromResult(new AiChatResponse("已核对验证状态。", [], "stop", null));
        }
    }
}
