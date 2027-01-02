namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Highlighting;
using StudioX.Application.CodeIntelligence;
using StudioX.Application.Editing;

public partial class MainWindow
{
    private CompletionWindow? completionWindow;
    private InsightWindow? signatureWindow;
    private CancellationTokenSource? assistCancellation;
    private Task assistTask = Task.CompletedTask;
    private long assistRevision;
    private bool renderingAssistancePreview;

    private void InitializeCodeAssistance()
    {
        SourceEditor.TextArea.TextEntered += Code_TextEntered;
        SourceEditor.TextArea.TextEntering += (_, e) =>
        {
            if (e.Text.Any(c => !char.IsLetterOrDigit(c) && c != '_'))
            {
                completionWindow?.Close();
            }
        };
        SourceEditor.TextArea.PreviewKeyDown += Code_PreviewKeyDown;
        InitializeInlineCompletion();
        SourceEditor.TextArea.Caret.PositionChanged += (_, _) => CancelCodeRequest();
        SourceEditor.LostKeyboardFocus += (_, _) => CancelCodeRequest();
        SourceEditor.IsVisibleChanged += (_, _) =>
        {
            if (!SourceEditor.IsVisible)
            {
                CloseCodeAssistance();
            }
        };
    }
    private void CancelCodeRequest()
    {
        assistRevision++;
        assistCancellation?.Cancel();
    }
    private void CloseCodeAssistance()
    {
        CancelInlineCompletion();
        CancelSymbolRequests();
        CancelCodeRequest();
        completionWindow?.Close();
        signatureWindow?.Close();
    }
    private bool IsCMakeDocument => activeDocument is not null && CMakeAssistanceService.Supports(activeDocument.RelativePath);
    private bool IsPythonDocument => activeDocument is not null && PythonAssistanceService.Supports(activeDocument.RelativePath);
    private bool IsVerilogDocument => activeDocument is not null && VerilogAssistanceService.Supports(activeDocument.RelativePath);
    private bool IsPluginLanguage => activeDocument is not null && pluginWorkspace?.SupportsLanguage(activeDocument.RelativePath) == true;
    private bool CanAssist => !closing && !SourceEditor.IsReadOnly && activeDocument is not null &&
        (IsCMakeDocument || IsPythonDocument || IsVerilogDocument || IsPluginLanguage || CodeIntelligenceService.Supports(activeDocument.RelativePath)) && IsActiveSourceTab;
    private bool IsCodeContext(out string linePrefix)
    {
        linePrefix = "";
        // 离线语言服务根据完整缓冲区判断上下文，包含 CMake 引号和 Python 三引号。
        if (IsCMakeDocument || IsPythonDocument || IsVerilogDocument)
        {
            return true;
        }
        if (SourceEditor.CaretOffset == 0)
        {
            return true;
        }
        var line = SourceEditor.Document.GetLineByOffset(SourceEditor.CaretOffset);
        linePrefix = SourceEditor.Document.GetText(line.Offset, SourceEditor.CaretOffset - line.Offset);
        if (linePrefix.AsSpan().TrimStart().StartsWith("#include", StringComparison.Ordinal))
        {
            return true;
        }
        if (SourceEditor.TextArea.GetService(typeof(IHighlighter)) is not IHighlighter highlighter)
        {
            return true;
        }
        var previous = SourceEditor.CaretOffset - 1;
        return !highlighter.HighlightLine(line.LineNumber).Sections.Any(section => section.Offset <= previous && section.Offset + section.Length > previous && section.Color.Name is "Comment" or "String");
    }
    private void Code_TextEntered(object? sender, TextCompositionEventArgs e)
    {
        if (!CanAssist || e.Text.Length != 1)
        {
            return;
        }
        var character = e.Text[0];
        if (IsVerilogDocument)
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '$' or '`')

            {
                QueueAssistance(signature: false);
            }
            return;
        }
        if (IsPythonDocument)
        {
            if (character is '(' or ',' or ')' or '=')
            {
                QueueAssistance(signature: true);
            }
            else if (char.IsLetterOrDigit(character) || character is '_' or '.')
            {
                QueueAssistance(signature: false);
            }
            else
            {
                CloseCodeAssistance();
            }
            return;
        }
        if (IsCMakeDocument)
        {
            if (character == ')')
            {
                CloseCodeAssistance();
                return;
            }
            if (char.IsLetterOrDigit(character) || character is '_' or '.' or '/' or '$' or '{' or '"' or '(' || char.IsWhiteSpace(character))
            {
                QueueAssistance(signature: false);
            }
            else
            {
                CloseCodeAssistance();
            }
            return;
        }
        if (character is '(' or ',' or ')')
        {
            QueueAssistance(signature: true);
            return;
        }
        QueueAssistance(signature: false, trigger: character);
    }
    private void Code_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HandleInlineCompletionKey(e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.OemQuestion or Key.Divide)
        {
            ToggleSourceComment();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Z && CanEditSource)
        {
            SourceEditor.Redo();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            CloseCodeAssistance();
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Space)
        {
            e.Handled = true;
            QueueAssistance(signature: false, manual: true);
        }
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Space)
        {
            e.Handled = true;
            QueueAssistance(signature: true, manual: true);
        }
    }
    private void CompleteCode_Click(object sender, RoutedEventArgs e)
    {
        SourceEditor.Focus();
        QueueAssistance(signature: false, manual: true);
    }
    private void ParameterInfo_Click(object sender, RoutedEventArgs e)
    {
        SourceEditor.Focus();
        QueueAssistance(signature: true, manual: true);
    }
    private void QueueAssistance(bool signature, bool manual = false, char? trigger = null)
    {
        if (manual)
        {
            CancelInlineCompletion();
        }
        CancelCodeRequest();
        var canAssist = CanAssist;
        var templateRequest = manual && !signature && CanEditSource;
        if (!canAssist && !templateRequest)
        {
            return;
        }
        var verilog = IsVerilogDocument;
        var pluginLanguage = IsPluginLanguage && !verilog && !IsPythonDocument && !IsCMakeDocument && !CodeIntelligenceService.Supports(activeDocument!.RelativePath);
        var cmake = IsCMakeDocument;
        var python = IsPythonDocument;
        bool LanguageReady() => canAssist && (cmake || python || verilog || pluginLanguage || services.Intelligence.IsReady);
        const string unavailable = "C/C++ 代码提示尚未就绪，请稍后重试。若持续无响应，请查看工程健康检查和分析日志。";
        if (!LanguageReady() && !templateRequest)
        {
            if (manual)
            {
                Status.Text = unavailable;
            }
            return;
        }
        var cancellation = new CancellationTokenSource();
        assistCancellation = cancellation;
        var revision = assistRevision;
        var document = SourceEditor.Document;
        var version = document.Version;
        var text = "";
        var offset = SourceEditor.CaretOffset;
        var path = activeDocument!.RelativePath;
        assistTask = RequestAssistanceAsync();
        async Task RequestAssistanceAsync()
        {
            try
            {
                if (!manual)
                {
                    var memberAccess = offset > 0 && document.GetCharAt(offset - 1) is '.' or '>';
                    await Task.Delay(memberAccess ? 0 : 60, cancellation.Token);
                }
                bool Current() => !cancellation.IsCancellationRequested && revision == assistRevision && (CanAssist || templateRequest && CanEditSource) &&
                    SourceEditor.Document == document && SourceEditor.CaretOffset == offset && document.Version == version;
                // 连续输入时，过期请求也不必在 UI 线程提取整行和重新检查语法高亮。
                if (!Current() || !IsCodeContext(out var linePrefix))
                {
                    return;
                }
                if (trigger is { } character && !CodeCompletionTrigger.ShouldComplete(linePrefix, linePrefix.Length, character))
                {
                    signatureWindow?.Close();
                    return;
                }
                // 停笔后才捕获缓冲区，连续输入取消的请求不再复制所有已打开文件。
                text = document.Text;
                IReadOnlyList<CodeTemplateEntry> templates = [];
                if (templateRequest)
                {
                    try
                    {
                        templates = await services.CodeTemplates.CompleteAsync(projectDirectory, CodeLanguage.ForFile(path), text, offset, cancellation.Token);
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (manual && Current())
                        {
                            Status.Text = "代码模板：" + ex.Message;
                        }
                        await RecordAnalysisFailureAsync("代码模板", ex);
                    }
                    if (!Current())
                    {
                        return;
                    }
                    if (!LanguageReady())
                    {
                        ShowCompletions([], text, offset, templates: templates);
                        if (completionWindow is null && canAssist)
                        {
                            Status.Text = unavailable;
                        }
                        return;
                    }
                }
                if (verilog)
                {
                    if (signature)
                    {
                        if (manual)
                        {
                            Status.Text = "Verilog 模块实例的端口和参数可输入点号或按 Ctrl+Space 补全。";
                        }
                        return;
                    }
                    var results = await services.Verilog.CompleteAsync(projectDirectory, path, text, offset, CaptureCodeDocuments(), cancellation.Token);
                    if (Current())
                    {
                        ShowCompletions(results, text, offset, templates: VerilogAssistanceService.IsCodeContext(text, offset) ? templates : []);
                        if (manual && completionWindow is null)
                        {
                            Status.Text = "当前位置没有匹配的 Verilog 提示。";
                        }
                    }
                    return;
                }
                if (pluginLanguage && pluginWorkspace is { } workspace)
                {
                    var results = await workspace.CompleteAsync(new("completion", path, text, offset, revision), cancellation.Token);
                    if (Current() && workspace == pluginWorkspace)
                    {
                        ShowCompletions(results.Select(r => new CodeSuggestion(r.Label, r.InsertText, r.Label, r.Detail, "插件语言扩展", 1, null, r.Label)).ToArray(), text, offset, templates: templates);
                    }
                    return;
                }
                if (python)
                {
                    var result = await services.Python.GetAsync(path, text, offset, cancellation.Token, currentProjectManifest?.MicroPython);
                    if (!Current())
                    {
                        return;
                    }
                    completionWindow?.Close();
                    signatureWindow?.Close();
                    if (!signature && (result.Suggestions.Count > 0 || templates.Count > 0))
                    {
                        ShowCompletions(result.Suggestions, text, offset, result.Signature, templates);
                    }
                    else if (result.Signature is not null)
                    {
                        ShowSignature(result.Signature);
                    }
                    else if (manual)
                    {
                        Status.Text = text.Length > 1024 * 1024 ? "Python 离线提示最多处理 1,048,576 个字符。" : "当前位置没有 Python 离线提示。";
                    }
                    return;
                }
                if (cmake)
                {
                    var result = await services.CMake.GetAsync(projectDirectory, path, text, offset, cancellation.Token);
                    if (!Current())
                    {
                        return;
                    }
                    completionWindow?.Close();
                    signatureWindow?.Close();
                    if (!signature && (result.Suggestions.Count > 0 || templates.Count > 0))
                    {
                        ShowCompletions(result.Suggestions, text, offset, result.Signature, templates);
                    }
                    else if (result.Signature is not null)
                    {
                        ShowSignature(result.Signature);
                    }
                    else if (manual)
                    {
                        Status.Text = "当前位置没有 CMake 提示。";
                    }
                    return;
                }
                var documents = CaptureCodeDocuments();
                if (signature)
                {
                    var result = await Task.Run(() => services.Intelligence.SignatureAsync(path, text, offset, cancellation.Token, documents), cancellation.Token);
                    if (!Current())
                    {
                        return;
                    }
                    signatureWindow?.Close();
                    if (result is not null)
                    {
                        ShowSignature(result);
                    }
                    else if (manual)
                    {
                        Status.Text = "当前位置没有可显示的函数参数。";
                    }
                }
                else
                {
                    var results = await Task.Run(() => services.Intelligence.CompleteAsync(path, text, offset, cancellation.Token, documents), cancellation.Token);
                    if (!Current())
                    {
                        return;
                    }
                    ShowCompletions(results, text, offset, templates: templates);
                    if (manual && results.Count == 0 && completionWindow is null)
                    {
                        Status.Text = "当前位置没有匹配的代码提示。";
                    }
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (manual && revision == assistRevision)
                {
                    Status.Text = "代码提示：" + ex.Message;
                }
                await RecordAnalysisFailureAsync("代码提示", ex);
            }
            finally
            {
                await FlushAnalysisLogQuietlyAsync();
                if (assistCancellation == cancellation)
                {
                    assistCancellation = null;
                }
                cancellation.Dispose();
            }
        }
    }
    private void ShowCompletions(IReadOnlyList<CodeSuggestion> suggestions, string snapshot, int offset, CodeSignature? context = null, IReadOnlyList<CodeTemplateEntry>? templates = null)
    {
        completionWindow?.Close();
        signatureWindow?.Close();
        if (suggestions.Count == 0 && (templates is null || templates.Count == 0))
        {
            return;
        }
        var prefixStart = offset;
        while (prefixStart > 0 && (char.IsLetterOrDigit(snapshot[prefixStart - 1]) || snapshot[prefixStart - 1] == '_'))
        {
            prefixStart--;
        }
        var window = new CompletionWindow(SourceEditor.TextArea) { Width = 610, MaxHeight = context is null ? 300 : 390, FontSize = 13, StartOffset = prefixStart, EndOffset = offset, CloseWhenCaretAtBeginning = false };
        SetAssistColors(window);
        var body = new DockPanel();
        var help = new TextBlock { Text = "↑↓ 选择     Tab / Enter 插入     Esc 关闭" + (IsCMakeDocument ? "     Ctrl+Shift+Space 用法" : ""), FontSize = 11, Margin = new Thickness(10, 6, 10, 6) };
        help.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(help, Dock.Bottom);
        body.Children.Add(help);
        if (context is not null)
        {
            var hint = new StackPanel { Margin = new Thickness(10, 6, 10, 5) };
            hint.Children.Add(new TextBlock { Text = context.Label, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            if (context.Parameters.Count > 0)
            {
                var parameter = new TextBlock { Text = context.Parameters[Math.Clamp(context.ActiveParameter, 0, context.Parameters.Count - 1)], FontSize = 12, Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap };
                parameter.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
                hint.Children.Add(parameter);
            }
            DockPanel.SetDock(hint, Dock.Bottom);
            body.Children.Add(hint);
        }
        window.CompletionList.MaxHeight = 245;
        window.Content = null;
        body.Children.Add(window.CompletionList);
        window.Content = body;
        var templateMatches = (templates ?? []).Where(entry => entry.Template.Shortcut.StartsWith(snapshot[prefixStart..offset], StringComparison.OrdinalIgnoreCase)).ToArray();
        var priority = suggestions.Count;
        foreach (var suggestion in suggestions)
        {
            var start = prefixStart;
            var end = offset;
            if (suggestion.Range is { } range)
            {
                try
                {
                    start = CodePositions.ToOffset(snapshot, range.Start);
                    end = CodePositions.ToOffset(snapshot, range.End);
                }
                catch (ArgumentOutOfRangeException)
                {
                    continue;
                }
                if (start > offset || end < offset || range.Start.Line != range.End.Line)
                {
                    continue;
                }
            }
            if (window.CompletionList.CompletionData.Count == 0)
            {
                window.StartOffset = start;
            }
            if (start != window.StartOffset)
            {
                continue;
            }
            if (suggestion.InsertText.All(c => char.IsLetterOrDigit(c) || c == '_') ||
                suggestion.Snippet is not null && suggestion.FilterText.All(c => char.IsLetterOrDigit(c) || c == '_'))
            {
                while (end < snapshot.Length && (char.IsLetterOrDigit(snapshot[end]) || snapshot[end] == '_'))
                {
                    end++;
                }
            }
            window.CompletionList.CompletionData.Add(new CodeCompletionData(SourceEditor.Document, WithGraphicalHint(suggestion), start, end, priority--,
                showSignature =>
                {
                    if (!showSignature)
                    {
                        return;
                    }
                    var insertedRevision = assistRevision;
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (insertedRevision == assistRevision)
                        {
                            QueueAssistance(signature: !IsCMakeDocument);
                        }
                    }, DispatcherPriority.Input);
                }, ex =>
                {
                    Status.Text = "代码提示：" + ex.Message;
                    services.Intelligence.RecordAnalysisLog("补全片段：" + ex);
                    _ = FlushAnalysisLogQuietlyAsync();
                }));
        }
        // 语言服务可能替换整个头文件路径；保留其原有范围，不让模板改变路径补全的行为。
        if (window.StartOffset == prefixStart)
        {
            foreach (var entry in templateMatches)
            {
                window.CompletionList.CompletionData.Add(new CodeTemplateCompletionData(SourceEditor.Document, entry, prefixStart, offset, (start, length) =>
                {
                    var target = CaptureTemplateTarget(start, length);
                    if (target is not null)
                    {
                        // 补全窗口先完成关闭，再弹出变量窗口，防止焦点移动丢失插入目标。
                        _ = Dispatcher.BeginInvoke(() => InsertCodeTemplate(entry.Template, target), DispatcherPriority.Input);
                    }
                }));
            }
        }
        if (window.CompletionList.CompletionData.Count == 0)
        {
            window.Close();
            return;
        }
        CancelInlineCompletion();
        completionWindow = window;
        window.Closed += (_, _) =>
        {
            if (completionWindow == window)
            {
                completionWindow = null;
            }
        };
        window.Show();
        if (renderingAssistancePreview)
        {
            window.Left = -20000;
        }
        window.CompletionList.ApplyTemplate();
        if (window.CompletionList.ListBox is { } list)
        {
            list.SetResourceReference(Control.BackgroundProperty, "Surface");
            list.SetResourceReference(Control.ForegroundProperty, "Text");
            list.ItemContainerStyle = (Style)FindResource("CodeCompletionItemStyle");
        }
        window.CompletionList.SelectItem(snapshot[window.StartOffset..offset]);
    }
    private void ShowSignature(CodeSignature signature)
    {
        var body = new StackPanel { Margin = new Thickness(12, 9, 12, 9), MaxWidth = 660 };
        body.Children.Add(new TextBlock { Text = signature.Label, FontFamily = new FontFamily("Cascadia Mono, Consolas"), TextWrapping = TextWrapping.Wrap });
        if (signature.Parameters.Count > 0)
        {
            var parameter = Math.Clamp(signature.ActiveParameter, 0, signature.Parameters.Count - 1);
            var current = new TextBlock { Text = (IsCMakeDocument ? "当前位置  ·  " : $"参数 {parameter + 1}/{signature.Parameters.Count}  ·  ") + signature.Parameters[parameter], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
            current.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            body.Children.Add(current);
        }
        if (signature.Documentation.Length > 0)
        {
            body.Children.Add(new TextBlock { Text = signature.Documentation, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        }
        var window = new InsightWindow(SourceEditor.TextArea) { Content = body, MaxWidth = 700 };
        SetAssistColors(window);
        signatureWindow = window;
        window.Closed += (_, _) =>
        {
            if (signatureWindow == window)
            {
                signatureWindow = null;
            }
        };
        window.Show();
        if (renderingAssistancePreview)
        {
            window.Left = -20000;
        }
    }
    private static void SetAssistColors(Window window)
    {
        window.SetResourceReference(Control.BackgroundProperty, "Surface");
        window.SetResourceReference(Control.ForegroundProperty, "Text");
        window.SetResourceReference(Control.BorderBrushProperty, "Border");
        window.BorderThickness = new Thickness(1);
    }
}
