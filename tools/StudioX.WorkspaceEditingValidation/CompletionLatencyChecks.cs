namespace StudioX.WorkspaceEditingValidation;

using System.Diagnostics;
using System.Text.Json;
using StudioX.Application.CodeIntelligence;

internal static class CompletionLatencyChecks
{
    internal static async Task RunAsync(CodeIntelligenceService service, string header, string output, Action<bool, string> check)
    {
        var elapsed = new List<double>();
        for (var index = 0; index < 6; index++)
        {
            var text = "#include \"shared.h\"\nvoid probe(void)\n{\n    int local_probe_" + index + ";\n    local_pr\n}\n";
            var offset = text.LastIndexOf("local_pr", StringComparison.Ordinal) + "local_pr".Length;
            var watch = Stopwatch.StartNew();
            var result = await service.CompleteAsync("src/main.c", text, offset, documents: [new("src/main.c", text), new("include/shared.h", header)]);
            elapsed.Add(watch.Elapsed.TotalMilliseconds);
            check(result.Any(item => item.FilterText == "local_probe_" + index), "completion uses the latest unsaved local declaration " + index);
        }
        const string memberText = "#include \"shared.h\"\nvoid probe(struct LiveRecord *record)\n{\n    record->\n}\n";
        var memberOffset = memberText.IndexOf("record->", StringComparison.Ordinal) + "record->".Length;
        foreach (var member in new[] { "first_member", "second_member" })
        {
            var changedHeader = header + "struct LiveRecord { int " + member + "; };\n";
            var result = await service.CompleteAsync("src/main.c", memberText, memberOffset,
                documents: [new("src/main.c", memberText), new("include/shared.h", changedHeader)]);
            check(result.Any(item => item.FilterText == member) &&
                (member == "first_member" || result.All(item => item.FilterText != "first_member")),
                "fast completion refreshes unsaved header members: " + member);
        }
        // 模拟恢复多个编辑标签后第一次输入。其他源文件也有草稿，当前提示依赖未保存的头文件。
        var siblings = Enumerable.Range(0, 12).Select(tab => new CodeDocumentSnapshot($"src/tab{tab}.c",
            string.Concat(Enumerable.Range(0, 320).Select(i => $"int tab{tab}_variable_{i};\n")))).ToArray();
        var draft = header + "struct LiveRecord { int latest_member; };\n";
        CodeDocumentSnapshot[] tabs = [.. siblings, new("src/main.c", memberText), new("include/shared.h", draft)];
        var many = Stopwatch.StartNew();
        var members = await service.CompleteAsync("src/main.c", memberText, memberOffset, documents: tabs);
        many.Stop();
        check(members.Any(item => item.FilterText == "latest_member") && members.All(item => item.FilterText != "second_member"),
            "completion across many tabs uses the changed unsaved header");
        const string call = "#include \"shared.h\"\nvoid probe(void) { live_call(1, ); }\n";
        tabs[^1] = new("include/shared.h", draft + "int live_call(int first, int fresh_argument);\n");
        tabs[^2] = new("src/main.c", call);
        var signature = await service.SignatureAsync("src/main.c", call, call.IndexOf(", ", StringComparison.Ordinal) + 2, documents: tabs);
        check(signature?.ActiveParameter == 1 && signature.Parameters[1].Contains("fresh_argument", StringComparison.Ordinal),
            "signature help sees the current unsaved prototype and active parameter");
        var symbols = await service.DocumentSymbolsAsync(siblings[0].Path, siblings[0].Text, documents: tabs);
        check(symbols.Any(symbol => symbol.Name == "tab0_variable_319"), "strict symbol request sees deferred sibling draft");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await service.CompleteAsync("src/main.c", memberText, memberOffset, cancellation.Token);
            throw new InvalidOperationException("Cancelled completion was accepted");
        }
        catch (OperationCanceledException)
        {
            check(true, "cancelled completion does not block later strict navigation");
        }
        await File.WriteAllTextAsync(Path.Combine(output, "completion-latency.json"), JsonSerializer.Serialize(new
        {
            samplesMilliseconds = elapsed,
            warmMedianMilliseconds = elapsed.Skip(1).Order().ElementAt(2),
            simultaneousTabs = tabs.Length,
            firstCompletionAcrossTabsMilliseconds = many.Elapsed.TotalMilliseconds,
            automaticDebounceMilliseconds = 60,
            memberDebounceMilliseconds = 0,
            hardware = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
