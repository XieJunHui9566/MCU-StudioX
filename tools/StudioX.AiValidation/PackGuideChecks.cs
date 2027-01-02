using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using StudioX.Application;
using StudioX.Application.Mcp;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

internal static class PackGuideChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        await using var services = new WorkbenchService(Path.Combine(root, "guide-runtime"), Path.Combine(root, "guide-data"));
        var pack = await ImportFixtureAsync(root, services.Packs);
        var file = Path.Combine(Path.GetDirectoryName(pack.RootDirectory)!, "agent-guide.md");
        check(File.Exists(file) && new FileInfo(file).Length is > 0 and <= 3072 &&
            (await PackRepository.VerifyAsync(pack)).ContentHash == pack.ContentHash,
            "Pack import adds a small guide outside the verified payload without changing its identity");

        var project = Path.Combine(root, "guide-project");
        var manifest = await new ProjectService().CreateAsync(pack, pack.Manifest.Devices[0].Id, "hal", "demo", project);
        var config = Path.Combine(project, ".studiox", "project.json");
        await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, project,
            new DenyStudioXMcpAuthorizer(), includePlugins: false));
        var transport = new CaptureTransport();
        var agent = new AiAgentService(transport, new(), session);
        const string suggestion = "    init();\n    start();";
        JsonElement sent = default;
        using var http = new HttpClient(new StubHandler(async request =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            sent = json.RootElement.Clone();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    choices = new[] { new { message = new { content = suggestion }, finish_reason = "stop" } }
                })
            };
        }));
        using var client = new AiChatClient(_ => "fixture-key", http);
        var inline = new AiInlineCompletionService(client, services.AiPackGuides);
        async Task CheckInlineAsync(ProjectManifest current, string? reference, string reason)
        {
            sent = default;
            var result = await inline.SuggestAsync(new AiSettings(EnableInlineCompletion: true), "C",
                "void boot(void) {\n", "\n}", current, default);
            var messages = sent.GetProperty("messages");
            using var data = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
            var present = data.RootElement.TryGetProperty("packGuide", out var guide);
            var matched = reference is null ? !present : present && guide.GetString() is { } text &&
                text.Contains(current.DeviceId, StringComparison.Ordinal) &&
                text.Contains("## 模板 " + current.TemplateId, StringComparison.Ordinal) &&
                reference.EndsWith(text, StringComparison.Ordinal);
            check(matched && result == suggestion && messages.GetArrayLength() == 2 &&
                !sent.TryGetProperty("tools", out _) && !sent.GetRawText().Contains("untrusted-fixture") &&
                !messages[0].GetProperty("content").GetString()!.Contains(root, StringComparison.OrdinalIgnoreCase) &&
                !data.RootElement.EnumerateObject().Any(field => field.Value.ToString().Contains(root, StringComparison.OrdinalIgnoreCase)),
                $"Multiline prediction follows the agent's verified guide selection without tools or paths for {reason}");
        }

        var original = await File.ReadAllBytesAsync(file);
        File.Delete(file); // 模拟已安装但尚未生成指南的旧包。
        var first = await agent.SendAsync(project, "检查工程");
        check((await File.ReadAllBytesAsync(file)).SequenceEqual(original),
            "First use backfills a legacy installation with the same guide");
        var hal = transport.Messages.Single(message => message.StudioXKind == "pack-guide");
        check(hal.Role == "user" && hal.Content is { } body && body.Contains(manifest.DeviceId, StringComparison.Ordinal) &&
            body.Contains("## 模板 hal", StringComparison.Ordinal) && !body.Contains("## 模板 spl", StringComparison.Ordinal) &&
            transport.Messages.All(message => message.Content?.Contains(root, StringComparison.OrdinalIgnoreCase) != true),
            "Agent receives exact device and template as reference data without local paths");
        await CheckInlineAsync(manifest, hal.Content, "HAL");
        var second = await agent.SendAsync(project, "继续检查", first.History);
        check(transport.Messages.Single(message => message.StudioXKind == "pack-guide") == hal,
            "Conversation replay retains exactly one copy of the selected guide");

        // 在同一路径切换模板，确保上一轮缓存中的指南不会混入下一次请求。
        var spl = manifest with
        {
            TemplateId = "spl"
        };
        await JsonStore.WriteAsync(config, spl);
        var changed = await agent.SendAsync(project, "检查当前模板", second.History);
        var replacement = transport.Messages.Single(message => message.StudioXKind == "pack-guide");
        check(replacement.Content is { } selected && selected.Contains("## 模板 spl", StringComparison.Ordinal) &&
            !selected.Contains("## 模板 hal", StringComparison.Ordinal) &&
            transport.Messages.All(message => message.Content != hal.Content),
            "Template change replaces the previous guide even when the conversation continues");
        await CheckInlineAsync(spl, replacement.Content, "SPL after HAL");

        async Task CheckSkippedAsync(ProjectManifest current, string reason)
        {
            await JsonStore.WriteAsync(config, current);
            await agent.SendAsync(project, "继续检查", changed.History);
            check(transport.Messages.All(message => message.StudioXKind != "pack-guide" &&
                message.Content != replacement.Content && message.Content != hal.Content &&
                message.Content?.Contains("untrusted-fixture", StringComparison.Ordinal) != true),
                $"Agent skips stale or unverified guidance for {reason}");
            await CheckInlineAsync(current, null, reason);
        }

        await CheckSkippedAsync(spl with
        {
            PackVersion = "9.9.9"
        }, "an unavailable pack version");
        await CheckSkippedAsync(spl with
        {
            PackContentHash = new string('0', 64)
        }, "a different content hash");
        await CheckSkippedAsync(spl with
        {
            DeviceId = "STM32F407VG"
        }, "an unlisted device");
        await CheckSkippedAsync(spl with
        {
            TemplateId = "unknown"
        }, "an unlisted template");
        "untrusted-fixture"u8.CopyTo(original);
        await File.WriteAllBytesAsync(file, original);
        await CheckSkippedAsync(spl, "a modified guide");
        check((await File.ReadAllBytesAsync(file)).SequenceEqual(original),
            "Reading an altered guide never silently overwrites it");
    }

    private static async Task<InstalledPack> ImportFixtureAsync(string root, PackRepository repository)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "guide-source")).FullName;
        var archive = Path.Combine(root, "guide.mcupack");
        var device = new DeviceDefinition("STM32F407ZG", "Fixture", "arm", 0x08000000, 1048576,
            0x20000000, 131072, "arm.gnu", "1.0.0", "arm-gnu-15.2.rel1", ["-mcpu=cortex-m4", "-mthumb"],
            [], [], [], "link.ld", [], [], [new("hal", "HAL", "Fixture", "templates/hal.c"),
                new("spl", "SPL", "Fixture", "templates/spl.c")]);
        await JsonStore.WriteAsync(Path.Combine(source, "manifest.json"),
            new PackManifest(1, "studiox.stm32f407", "1.0.0", "Fixture", "Fixture", [device]));
        await File.WriteAllTextAsync(Path.Combine(source, "link.ld"), "/* offline */");
        Directory.CreateDirectory(Path.Combine(source, "templates"));
        foreach (var template in device.Templates)

        {
            await File.WriteAllTextAsync(Path.Combine(source, template.EntryFile), "int main(void) { while (1) {} }");
        }
        await PackArchiveWriter.WriteAsync(source, archive);
        return await repository.ImportAsync(archive);
    }

    private sealed class CaptureTransport : IAiAgentTransport
    {
        public IReadOnlyList<AiChatMessage> Messages { get; private set; } = [];

        public Task<AiChatResponse> CompleteAsync(AiSettings settings, AiChatRequest request,
            CancellationToken token = default)
        {
            Messages = request.Messages;
            return Task.FromResult(new AiChatResponse("完成", [], "stop", "fixture"));
        }
    }
}
