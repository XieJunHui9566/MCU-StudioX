namespace StudioX.Desktop;

using System.Windows.Input;
using ICSharpCode.AvalonEdit.Document;
using StudioX.Application;
using StudioX.Foundation;

public partial class MainWindow
{
    private AiInlineCompletionService inlineCompletionService = null!;
    private InlineCompletionRenderer inlineRenderer = null!;
    private AiSettings? inlineSettings;
    private CancellationTokenSource? inlineCancellation;
    private Task inlineCompletionTask = Task.CompletedTask;
    private long inlineRetryAfter;

    private void InitializeInlineCompletion()
    {
        inlineCompletionService = new AiInlineCompletionService(services.AiChat, services.AiPackGuides);
        inlineRenderer = new InlineCompletionRenderer(SourceEditor);
        var area = SourceEditor.TextArea;
        area.TextView.ElementGenerators.Add(inlineRenderer);
        area.TextView.BackgroundRenderers.Add(inlineRenderer);
        area.TextEntered += (_, e) =>
        {
            if (e.Text.Length > 0)
            {
                QueueInlineCompletion();
            }
        };
        area.Caret.PositionChanged += (_, _) => CancelInlineCompletion();
        area.SelectionChanged += (_, _) => CancelInlineCompletion();
        SourceEditor.TextChanged += (_, _) => CancelInlineCompletion();
        SourceEditor.DocumentChanged += (_, _) => CancelInlineCompletion();
        SourceEditor.LostKeyboardFocus += (_, _) => CancelInlineCompletion();
        Deactivated += (_, _) => CancelInlineCompletion();
        Closed += (_, _) => CancelInlineCompletion();
    }

    internal async Task LoadInlineCompletionSettingsAsync()
    {
        try
        {
            var settings = await services.AiSettings.LoadForEditAsync();
            if (!settings.EnableInlineCompletion)
            {
                return;
            }
            AiSettingsService.Validate(settings);
            ConfigureInlineCompletion(services.AiCredentials.HasApiKey(settings.BaseUrl) ? settings : null);
        }
        catch (Exception ex)
        {
            ConfigureInlineCompletion(null);
            Log($"AI 代码预测未启用，无法读取接口设置（{ex.GetType().Name}）。");
        }
    }

    private void ConfigureInlineCompletion(AiSettings? settings)
    {
        CancelInlineCompletion();
        inlineRetryAfter = 0;
        inlineSettings = settings is { EnableInlineCompletion: true } ? settings : null;
    }

    private void CancelInlineCompletion()
    {
        var previous = inlineCancellation;
        inlineCancellation = null;
        previous?.Cancel();
        inlineRenderer?.Show(null);
    }

    private bool CanPredictHere() =>
        inlineSettings is not null && !closing && CanEditSource && SourceEditor.IsVisible &&
        (SourceEditor.IsKeyboardFocusWithin || renderingAssistancePreview) &&
        SourceEditor.SelectionLength == 0 && !SourceEditor.TextArea.Caret.IsInVirtualSpace &&
        completionWindow is null && !SourceEditor.TextArea.StackedInputHandlers.OfType<CompletionSnippetSession>().Any();

    private void QueueInlineCompletion()
    {
        CancelInlineCompletion();
        if (inlineSettings is not { } settings || Environment.TickCount64 < inlineRetryAfter ||
            !CanPredictHere() || activeDocument is not { } source)
        {
            return;
        }
        var language = CodeLanguage.ForFile(source.RelativePath);
        if (language is not ("C" or "C++" or "Python" or "Verilog" or "CMake" or "Assembly" or "Devicetree"))
        {
            return;
        }
        var directory = projectDirectory;
        var project = currentProjectManifest;
        var document = SourceEditor.Document;
        var version = document.Version;
        var offset = SourceEditor.CaretOffset;
        var line = document.GetLineByOffset(offset);
        // 不覆盖行内已有语句；允许光标紧靠编辑器自动配对的闭合符号。
        var right = line.EndOffset - offset;
        if (line.Length > 2400 || right > 16 ||
            right > 0 && document.GetText(offset, right).Any(c => !")]};,\"' \t".Contains(c)))
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        inlineCancellation = cancellation;
        inlineCompletionTask = RequestAsync();

        bool Current() => inlineCancellation == cancellation && !cancellation.IsCancellationRequested &&
            projectDirectory == directory && ReferenceEquals(project, currentProjectManifest) &&
            CanPredictHere() && SourceEditor.Document == document && document.Version == version &&
            SourceEditor.CaretOffset == offset && inlineSettings == settings;

        async Task RequestAsync()
        {
            try
            {
                await Task.Delay(500, cancellation.Token);
                if (!Current())
                {
                    return;
                }
                // 仅在停笔且没有常规候选时截取附近代码，不复制完整缓冲区，也不发送文件路径。
                var start = Math.Max(0, offset - 2400);
                var prefix = document.GetText(start, offset - start);
                var suffix = document.GetText(offset, Math.Min(800, document.TextLength - offset));
                cancellation.CancelAfter(TimeSpan.FromSeconds(10));
                var suggestion = await Task.Run(() => inlineCompletionService.SuggestAsync(
                    settings, language, prefix, suffix, directory is null ? null : project,
                    cancellation.Token), cancellation.Token);
                if (Current() && !string.IsNullOrWhiteSpace(suggestion))

                {
                    inlineRenderer.Show(new(document, version, offset, suggestion));
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // 切换文档或继续键入使旧请求失效；超时也不应打断编辑。
            }
            catch (Exception ex)
            {
                if (!Current())
                {
                    return;
                }
                // 服务端报错可能包含代码片段，只显示错误类别并暂缓重试。
                inlineRetryAfter = Environment.TickCount64 + 30000;
                var reason = ex is StudioXException fault ? fault.Code : ex.GetType().Name;
                Status.Text = $"AI 代码预测暂不可用（{reason}），请检查 AI 接口设置。";
            }
            finally
            {
                if (inlineCancellation == cancellation)
                {
                    inlineCancellation = null;
                }
                cancellation.Dispose();
            }
        }
    }

    private bool HandleInlineCompletionKey(Key key, ModifierKeys modifiers)
    {
        if (key == Key.Escape && inlineRenderer.Current is not null)
        {
            CancelInlineCompletion();
            return true;
        }
        if (key != Key.Tab || modifiers != ModifierKeys.None || inlineRenderer.Current is not { } item)

        {
            return false;
        }
        var accept = inlineRenderer.IsDrawn && CanPredictHere() && SourceEditor.Document == item.Document &&
            item.Document.Version == item.Version && SourceEditor.CaretOffset == item.Offset;
        CancelInlineCompletion();
        if (!accept)
        {
            return false;
        }
        CancelCodeRequest();
        var line = item.Document.GetLineByOffset(item.Offset);
        var insertion = item.Text.ReplaceLineEndings(TextUtilities.GetNewLineFromDocument(item.Document, line.LineNumber));
        using (item.Document.RunUpdate())
        {
            item.Document.Insert(item.Offset, insertion);
            SourceEditor.CaretOffset = item.Offset + insertion.Length;
        }
        SourceEditor.TextArea.Caret.BringCaretToView();
        return true;
    }
}
