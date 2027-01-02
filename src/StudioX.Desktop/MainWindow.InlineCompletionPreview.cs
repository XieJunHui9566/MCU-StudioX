namespace StudioX.Desktop;

using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Application.CodeIntelligence;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

public partial class MainWindow
{
    // 真实编辑器和协议编码，网络与凭据均替换为内存夹具。
    internal async Task RenderInlineCompletionPreviewAsync(string directory)
    {
        var checks = new List<string>();
        void Check(bool ok, string message)
        {
            if (!ok)
            {
                throw new InvalidOperationException(message);
            }
            checks.Add(message);
        }
        async Task Settle()
        {
            UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ContextIdle);
        }
        bool Press(Key key)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(SourceEditor)!, 0, key)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            };
            SourceEditor.TextArea.RaiseEvent(args);
            return args.Handled;
        }
        const string prefix = "#include <stdint.h>\r\n\r\nuint16_t read_word(uint8_t high, uint8_t low)\r\n{\r\n    return";
        const string tail = "\r\n}\r\n";
        const string prediction = "((uint16_t)high << 8) | low;";
        var handler = new InlinePreviewHttpHandler { Text = prediction };
        using var http = new HttpClient(handler);
        using var client = new AiChatClient(_ => "offline-test", http);
        var settings = new AiSettings(BaseUrl: "https://inline.invalid/v1", EnableInlineCompletion: true);
        var service = inlineCompletionService;
        inlineCompletionService = new AiInlineCompletionService(client, services.AiPackGuides);
        renderingAssistancePreview = true;
        projectDirectory = directory;
        try
        {
            await services.AiSettings.SaveAsync(settings);
            Check((await services.AiSettings.LoadAsync()).EnableInlineCompletion, "Prediction preference survives reload");
            ShowSource(new SourceDocument("main.c", prefix + tail, Encoding.UTF8, "preview", false));
            SourceEditor.Text = prefix + tail;
            SourceEditor.CaretOffset = prefix.Length;
            SourceEditor.Select(prefix.Length, 0);
            SourceEditor.Document.UndoStack.ClearAll();
            await Settle();
            ApplyAiConfiguration(settings, false);
            SourceEditor.TextArea.PerformTextInput(" ");
            await inlineCompletionTask;
            Check(handler.Count == 0 && inlineRenderer.Current is null, "No API key, no prediction request");
            ApplyAiConfiguration(settings with
            {
                EnableInlineCompletion = false
            }, true);
            QueueInlineCompletion();
            await inlineCompletionTask;
            Check(handler.Count == 0 && !HandleInlineCompletionKey(Key.Tab, ModifierKeys.None), "Off leaves Tab alone");
            ApplyAiConfiguration(settings, true);
            SourceEditor.Undo();
            SourceEditor.CaretOffset = prefix.Length;
            SourceEditor.TextArea.PerformTextInput(" ");
            var text = SourceEditor.Text;
            await inlineCompletionTask;
            await Settle();
            Check(handler.Count == 1 && inlineRenderer.Current?.Text == prediction && SourceEditor.Text == text,
                "Typing previews one suggestion without modifying the buffer");
            foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light })
            {
                ApplyTheme(theme);
                await Settle();
                Render(this, Path.Combine(directory, "inline-" + theme.Id + ".png"));
                Check(inlineRenderer.IsDrawn, theme.Id + " gray preview is visible");
            }
            Check(!HandleInlineCompletionKey(Key.Tab, ModifierKeys.Shift), "Shift+Tab remains available");
            Check(Press(Key.Tab) && SourceEditor.Text == prefix + " " + prediction + tail && inlineRenderer.Current is null,
                "Tab accepts exactly the visible insertion");
            SourceEditor.Undo();
            Check(SourceEditor.Text == text && !HandleInlineCompletionKey(Key.Tab, ModifierKeys.None), "Single undo and normal Tab");
            SourceEditor.CaretOffset = prefix.Length + 1;
            QueueInlineCompletion();
            await inlineCompletionTask;
            Check(Press(Key.Escape) && inlineRenderer.Current is null && SourceEditor.Text == text, "Escape dismisses");
            QueueInlineCompletion();
            var pending = inlineCompletionTask;
            SourceEditor.CaretOffset--;
            await pending;
            Check(handler.Count == 2 && inlineRenderer.Current is null, "Moving before debounce sends nothing");
            SourceEditor.CaretOffset++;
            handler.Hold = true;
            QueueInlineCompletion();
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            SourceEditor.TextArea.PerformTextInput("a");
            await handler.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            handler.Hold = false;
            ShowCompletions([new CodeSuggestion("adc", "adc", "adc", "", "", 1, null, "")],
                SourceEditor.Text, SourceEditor.CaretOffset);
            await inlineCompletionTask;
            Check(completionWindow is not null && inlineRenderer.Current is null && !HandleInlineCompletionKey(Key.Tab, ModifierKeys.None),
                "New input cancels in-flight prediction and native suggestions have priority");
            CloseCodeAssistance();
            SourceEditor.Text = "func(x)";
            SourceEditor.CaretOffset = 6;
            handler.Text = ", y)";
            QueueInlineCompletion();
            await inlineCompletionTask;
            await Settle();
            Check(Press(Key.Tab) && SourceEditor.Text == "func(x, y)", "Right delimiter retained once");
            const string begin = "#include <stdint.h>\r\n\r\nuint8_t frame_sum(const uint8_t *data, uint16_t size)\r\n{\r\n    uint8_t sum = 0;\r\n    for (";
            const string rest = "\r\n    return sum;\r\n}\r\n";
            const string block = "uint16_t i = 0; i < size; ++i)\n    {\n        sum += data[i];\n    }";
            SourceEditor.Text = begin + rest;
            SourceEditor.CaretOffset = begin.Length;
            SourceEditor.Document.UndoStack.ClearAll();
            await Settle();
            var view = SourceEditor.TextArea.TextView;
            double NextTop() => view.GetVisualLine(7)?.VisualTop ?? throw new InvalidOperationException("Missing real line after preview");
            var originalTop = NextTop();
            var lineCount = SourceEditor.Document.LineCount;
            var version = SourceEditor.Document.Version;
            handler.Text = block;
            QueueInlineCompletion();
            await inlineCompletionTask;
            await Settle();
            foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light })
            {
                ApplyTheme(theme);
                await Settle();
                Render(this, Path.Combine(directory, "block-" + theme.Id + ".png"));
                Check(inlineRenderer.IsDrawn && NextTop() - originalTop >= 3 * view.DefaultLineHeight - 1,
                    theme.Id + " complete block reserves space above the next statement");
            }
            Check(SourceEditor.Document.Version == version && lineCount == SourceEditor.Document.LineCount &&
                !SourceEditor.CanUndo && SourceEditor.CaretOffset == begin.Length, "Block preview keeps source, lines, caret and undo intact");
            Check(Press(Key.Escape), "Escape cancels the entire block");
            await Settle();
            Check(Math.Abs(NextTop() - originalTop) < 1 && SourceEditor.Text == begin + rest, "Escape restores original layout");
            QueueInlineCompletion();
            await inlineCompletionTask;
            await Settle();
            var inserted = block.Replace("\n", "\r\n", StringComparison.Ordinal);
            Check(Press(Key.Tab) && SourceEditor.Text == begin + inserted + rest && SourceEditor.CaretOffset == begin.Length + inserted.Length,
                "Tab accepts all lines with CRLF and preserves the following statement");
            SourceEditor.Undo();
            await Settle();
            Check(SourceEditor.Text == begin + rest && !SourceEditor.CanUndo &&
                Math.Abs(NextTop() - originalTop) < 1, "One undo removes all inserted lines and restores layout");
            SourceEditor.Text = "if (ready) {}\nnext();";
            SourceEditor.CaretOffset = "if (ready) {".Length;
            handler.Text = "\n\tstart();\n\tfinish();\n}";
            QueueInlineCompletion();
            await inlineCompletionTask;
            await Settle();
            Render(this, Path.Combine(directory, "paired-block.png"));
            Check(Press(Key.Tab) && SourceEditor.Text == "if (ready) {\n\tstart();\n\tfinish();\n}\nnext();",
                "Block keeps LF, tab indentation and the auto-paired closing brace");
            SourceEditor.Text = "void run(void)\n{\n    \n}\n";
            SourceEditor.CaretOffset = "void run(void)\n{\n    ".Length;
            handler.Text = "    init();\n    step();";
            QueueInlineCompletion();
            await inlineCompletionTask;
            await Settle();
            Check(Press(Key.Tab) && SourceEditor.Text == "void run(void)\n{\n    init();\n    step();\n}\n",
                "Existing indentation is not duplicated on the first line");
            var page = string.Concat(Enumerable.Repeat("/* input */\n", 70));
            SourceEditor.Text = page;
            SourceEditor.CaretOffset = page.Length;
            SourceEditor.ScrollToEnd();
            await Settle();
            handler.Text = "void run(void)\n{\n    init();\n    while (1)\n    {\n        step();\n    }\n}";
            QueueInlineCompletion();
            await inlineCompletionTask;
            await Settle();
            await Settle();
            Render(this, Path.Combine(directory, "bottom-block.png"));
            Check(inlineRenderer.IsDrawn && Press(Key.Tab) && SourceEditor.Text == page + handler.Text,
                "Eight lines are visible and accepted at the end of the viewport on an empty line");
            SourceEditor.ScrollToHome();
            SourceEditor.Text = "int n = 0;\nnext();";
            SourceEditor.CaretOffset = "int n = 0;".Length;
            handler.Text = "\nn++;\nn++;";
            QueueInlineCompletion();
            await inlineCompletionTask;
            await Settle();
            Check(inlineRenderer.IsDrawn, "Block ready for caret navigation");
            System.Windows.Documents.EditingCommands.MoveRightByCharacter.Execute(null, SourceEditor.TextArea);
            await Settle();
            Check(inlineRenderer.Current is null && SourceEditor.CaretOffset == "int n = 0;\n".Length,
                "Right arrow crosses the preview in one keystroke");
            Check(handler.Guide is null, "An unbound document sends no pack guide");
            // 隔离包和模拟响应走真实编辑器的停笔、请求、清除与 Tab 路径。
            var fixture = Directory.CreateDirectory(Path.Combine(directory, "fixture")).FullName;
            var device = new DeviceDefinition("PY32F030x4", "Fixture", "arm", 0x08000000, 16384, 0x20000000, 2048,
                "test.toolset", "1.0.0", "test-gcc", [], [], [], [], "link.ld", [], [],
                [new("hal", "HAL", "Fixture", "hal.c"), new("ll", "LL", "Fixture", "ll.c")]);
            await JsonStore.WriteAsync(Path.Combine(fixture, "manifest.json"),
                new PackManifest(1, "puya.py32f030", "1.0.0", "Fixture", "Fixture", [device]));
            await File.WriteAllTextAsync(Path.Combine(fixture, "link.ld"), "/* fixture */");
            foreach (var template in device.Templates)

            {
                await File.WriteAllTextAsync(Path.Combine(fixture, template.EntryFile), "int main(void) { while (1) {} }");
            }
            var archive = fixture + ".mcupack";
            await PackArchiveWriter.WriteAsync(fixture, archive);
            var pack = await services.Packs.ImportAsync(archive);
            var hal = ProjectService.Plan(pack, device.Id, "hal", "demo").Project;
            currentProjectManifest = hal;
            SourceEditor.Text = "#include \"py32f0xx.h\"\n\nint main(void)\n{\n    \n}";
            SourceEditor.CaretOffset = SourceEditor.Text.Length - 2;
            handler.Text = "HAL_Init();\n    while (1)\n    {\n    }";
            QueueInlineCompletion();
            await inlineCompletionTask;
            await Settle();
            Check(inlineRenderer.IsDrawn && handler.Guide is { } halGuide && halGuide.Contains(device.Id) &&
                halGuide.Contains("HAL_Init()") && !halGuide.Contains("## 模板 ll"), "Editor sends only the selected PY32 HAL guide");
            currentProjectManifest = hal with
            {
                TemplateId = "ll"
            };
            Check(inlineRenderer.Current is null && !HandleInlineCompletionKey(Key.Tab, ModifierKeys.None),
                "Switching templates invalidates an already visible suggestion");
            handler.Text = "SystemCoreClockUpdate();\n    while (1)\n    {\n    }";
            QueueInlineCompletion();
            await inlineCompletionTask;
            await Settle();
            Check(handler.Guide is { } llGuide && llGuide.Contains("## 模板 ll") && !llGuide.Contains("HAL_Init()") &&
                Press(Key.Tab) && SourceEditor.Text.Contains(handler.Text), "LL guide replaces HAL before multiline Tab acceptance");
            var priorCount = handler.Count;
            QueueInlineCompletion();
            var switching = inlineCompletionTask;
            currentProjectManifest = null;
            await switching;
            Check(handler.Count == priorCount && inlineRenderer.Current is null, "Leaving the project cancels pending guide requests");
            SourceEditor.Text = "return ";
            SourceEditor.CaretOffset = SourceEditor.Text.Length;
            QueueInlineCompletion();
            await inlineCompletionTask;
            Check(inlineRenderer.Current is not null, "Suggestion available before document change");
            ShowSource(new SourceDocument("other.c", "int value;", Encoding.UTF8, "other", false));
            Check(inlineRenderer.Current is null && !HandleInlineCompletionKey(Key.Tab, ModifierKeys.None), "No stale text across files");
            await JsonStore.WriteAsync(Path.Combine(directory, "result.json"), new
            {
                passed = true,
                network = false,
                checks
            });
        }
        finally
        {
            ConfigureInlineCompletion(null);
            CloseCodeAssistance();
            await inlineCompletionTask;
            await assistTask;
            // 仅标记隔离内存夹具，避免结束离线预览时弹出保存确认。
            foreach (var session in editorDocuments)

            {
                session.Source = session.Source with
                {
                    Text = session.Buffer.Text
                };
            }
            inlineCompletionService = service;
            renderingAssistancePreview = false;
        }
    }

    private sealed class InlinePreviewHttpHandler : HttpMessageHandler
    {
        public int Count
        {
            get; private set;
        }
        public string? Guide
        {
            get; private set;
        }
        public string Text { get; set; } = "";
        public bool Hold
        {
            get; set;
        }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            using var data = JsonDocument.Parse(body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            Guide = data.RootElement.TryGetProperty("packGuide", out var guide) ? guide.GetString() : null;
            if (Hold)
            {
                Started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                finally
                {
                    Cancelled.TrySetResult();
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = Text }, finish_reason = "stop" } }
                }), Encoding.UTF8, "application/json")
            };
        }
    }
}
