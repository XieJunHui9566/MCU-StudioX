using System.Net;
using System.Text;
using System.Text.Json;
using StudioX.Application;

internal static class InlineCompletionChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var requests = new List<JsonElement>();
        var reads = 0;
        var result = " 42;";
        var finish = "stop";
        using var http = new HttpClient(new StubHandler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            requests.Add(body.RootElement.Clone());
            var json = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = result }, finish_reason = finish } }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }));
        using var client = new AiChatClient(_ =>
        {
            reads++;
            return "synthetic-key";
        }, http);
        var service = new AiInlineCompletionService(client);
        var off = new AiSettings(ReasoningEffort: "max");
        var on = off with
        {
            EnableInlineCompletion = true
        };
        check(await service.SuggestAsync(off, "C", "int answer =", "", default) is null &&
            await service.SuggestAsync(on, "C", " ", "", default) is null && requests.Count == 0 && reads == 0,
            "Disabled or empty completion bypasses credentials and transport");

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try
        {
            await service.SuggestAsync(on, "C", "int answer =", "", cancel.Token);
            throw new InvalidOperationException("Expected cancellation");
        }
        catch (OperationCanceledException)
        {
            check(reads == 0 && requests.Count == 0, "Stale completion makes no request");
        }

        const string line = "\nint answer =";
        var prefix = "outside🙂" + new string('x', 2399 - line.Length) + line;
        var suffix = "\n" + new string('y', 798) + "🙂outside";
        var suggestion = await service.SuggestAsync(on, "C", prefix, suffix, default);
        check(suggestion == " 42;" && requests.Count == 1 && reads == 1, "Preserve the leading space of a single insertion");
        var sent = requests.Single();
        var messages = sent.GetProperty("messages");
        check(messages.GetArrayLength() == 2 && messages[0].GetProperty("role").GetString() == "system" &&
            messages[1].GetProperty("role").GetString() == "user" && !sent.GetProperty("stream").GetBoolean() &&
            sent.GetProperty("max_tokens").GetInt32() == 256 && sent.GetProperty("reasoning_effort").GetString() == "none" &&
            !sent.TryGetProperty("tools", out _) && !sent.GetRawText().Contains("synthetic-key"),
            "Prediction is a bounded, non-agent request without chat history, tools or credentials in the body");
        using var context = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
        check(context.RootElement.GetProperty("language").GetString() == "C" &&
            context.RootElement.GetProperty("prefix").GetString() == prefix[^2399..] &&
            context.RootElement.GetProperty("suffix").GetString() == suffix[..799],
            "Only nearby source is submitted and clipping preserves Unicode boundaries");

        async Task<string?> Predict(string answer, string before = "int answer =", string after = "")
        {
            result = answer;
            return await service.SuggestAsync(on, "C", before, after, default);
        }
        check(await Predict("int answer = 42;\n") == " 42;" && await Predict("int answer =") is null &&
            await Predict("GPIO_PIN_5", "mask = GPIO_") == "PIN_5", "Remove full-line and identifier echoes");
        check(await Predict("GPIO_PIN_5);", "set_pin(", ");\nnext();") == "GPIO_PIN_5" &&
            await Predict(");", "set_pin(5", ");") is null, "Existing suffix is not inserted twice");
        check(await Predict("g()", "f(", ")") == "g()" && await Predict("g())", "f(", ")") == "g()" &&
            await Predict("g(\")\")", "f(", ")") == "g(\")\")", "Keep closing parentheses of nested calls");
        check(await Predict("b[i]", "a[", "]") == "b[i]" && await Predict("b[i]]", "a[", "]") == "b[i]" &&
            await Predict("b[i]]", "a[c[", "]]") == "b[i]", "Keep nested subscripts when an outer bracket already exists");
        check(await Predict("index;", "i") == "index;" && await Predict("int answer =", "int answer = ") is null &&
            await Predict(")", "f(", ")") is null, "One-character prefix is not stripped and empty insertions are suppressed");
        check(await Predict(" 42;\r\n    count++;\r\tlog(count);\n") == " 42;\n    count++;\n\tlog(count);",
            "Normalize CRLF, CR and LF without reindenting later lines");
        check(await Predict("    if (ok) {\n        work();\n    }", "main() {\n    ") == "if (ok) {\n        work();\n    }" &&
            await Predict("\n\t\tfoo();\n\tbar();", "run() {\n\t") == "\tfoo();\n\tbar();" &&
            await Predict("read();\n    write();", "main() {\n    ") == "read();\n    write();",
            "Only the already typed first-line indentation is removed");
        check(await Predict("    if (ok) {\n        work();\n    }", "    if (ok) {", "}") == "\n        work();\n    " &&
            await Predict("\n\twork();\n}", "if (ok) {", "}") == "\n\twork();\n" &&
            await Predict("\n\twork();\n    ", "    if (ok) {", "}") == "\n\twork();\n    " &&
            await Predict("\n    a,\n    b\n)", "f(", ")") == "\n    a,\n    b\n",
            "Keep the line break and indentation that place an existing closing delimiter on its own line");
        const string inner = "if (ready) {\n        start();\n    }";
        check(await Predict(inner, "void f() {\n    ", "\r\n    }") == inner &&
            await Predict(inner + "\n}", "void f() {\n    ", "\r\n}") == inner &&
            await Predict("\n    g(\n        x\n    )", "f(", "\n    )") == "\n    g(\n        x\n    )",
            "Retain a nested block or call when its closing line matches an outer closing line");
        check(await Predict("work();\n    finish();\n}", "    ", "\r\n    finish();\r\n}") == "work();" &&
            await Predict("\n    finish();\n}", "work();", "\n    finish();\n}") is null,
            "Trim an already present multi-line suffix only once");
        var eight = string.Join("\n", Enumerable.Repeat("work();", 8));
        check(await Predict(eight, "if (ok) {\n") == eight && await Predict(eight + "\nmore();") is null &&
            await Predict(string.Join("\n", Enumerable.Repeat(new string('x', 300), 4))) is null,
            "Allow eight lines while refusing oversized snippets without partial insertion");
        foreach (var invalid in new[] { "", "  ", "<NO_COMPLETION>", "```c\n42;\n```", "42;\n以下是解释", "42;\rExplanation: more",
                     "42;\n   ```", "42;\u2028more", "\u202e42;", "Here is some code:", "以下是代码", "42;\0", new string('x', 321) })
        {
            check(await Predict(invalid) is null, "Discard non-insertion response");
        }
        finish = "length";
        check(await Predict(" HAL_GPIO_") is null && await Predict("work();\nif (ok) {") is null, "Discard truncated output");
        finish = "stop";
        await service.SuggestAsync(on with
        {
            BaseUrl = "https://example.test/v1"
        }, "C", "test", "", default);
        check(!requests[^1].TryGetProperty("reasoning_effort", out _), "Other compatible providers omit private reasoning options");
        await client.CompleteAsync(on, new AiChatRequest([new("user", "chat")]));
        check(!requests[^1].TryGetProperty("max_tokens", out _) && requests[^1].GetProperty("reasoning_effort").GetString() == "max",
            "Ordinary chat keeps its own reasoning effort and output budget");
    }
}
