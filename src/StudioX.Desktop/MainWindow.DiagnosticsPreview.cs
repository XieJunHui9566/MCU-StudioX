namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Application.CodeIntelligence;

public partial class MainWindow
{
    public async Task RenderDiagnosticsPreviewAsync(string directory)
    {
        diagnosticPoll.Stop();
        var checks = new List<string>();
        void Check(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
            checks.Add(message);
        }
        EditorProblemRow[] rows =
        [
            new(new("src/main.c", 12, 5, false, "Use of undeclared identifier 'LED1'"), "实时 · clangd", ""),
            new(new("device/studiox/StudioX_System.h", 6, 1, true, "Included header alta.h is not used directly (fix available)"), "实时 · clangd", ""),
            new(new("src/main.c", 18, 9, true, "unused variable ‘counter’ [-Wunused-variable]"), "构建", ""),
            new(new("include/board.h", 3, 1, false, "'device.h' file not found\nIncluded from board.h:3"), "构建", "")
        ];
        ProblemsGrid.ItemsSource = rows;
        ProblemsGrid.SelectedItem = rows[1];
        ProblemsTab.Header = $"问题 ({rows.Length})";
        ShowBottom(4);
        BottomRow.Height = new GridLength(330);
        foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light })
        {
            ApplyTheme(theme);
            UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ContextIdle);
            var labels = Descendants<TextBlock>(ProblemsGrid).ToArray();
            var row = (DataGridRow)ProblemsGrid.ItemContainerGenerator.ContainerFromItem(rows[1]);
            Check(labels.Any(t => t.Text == rows[1].ChineseMessage) && labels.Any(t => t.Text == rows[1].Message), theme.Id + ": Chinese and original English both rendered");
            Check(Descendants<TextBlock>(row).Single(t => t.Text == "警告 Warning").Foreground.ToString() == FindResource("DiagnosticWarning").ToString(), theme.Id + ": selected warning keeps severity color");
            Check(labels.First(t => t.Text == "错误 Error").Foreground.ToString() == FindResource("DiagnosticError").ToString(), theme.Id + ": error is colored independently of warning");
            Check(row.ActualHeight >= 48 && !double.IsNaN(row.ActualHeight), theme.Id + ": bilingual row expands vertically");
            Render(ProblemsGrid, Path.Combine(directory, "problems-" + theme.Id + ".png"));
        }
        Width = 1100;
        Height = 760;
        ApplyTheme(ThemeService.Dark);
        UpdateLayout();
        await Dispatcher.InvokeAsync(() =>
        {
        }, DispatcherPriority.ContextIdle);
        Check(ProblemsGrid.Columns[^1].ActualWidth >= 240, "compact window keeps a readable description column");
        var column = ProblemsGrid.Columns[^1];
        Check(column.ClipboardContentBinding is System.Windows.Data.Binding { Path.Path: "BilingualMessage" }, "copying diagnostic description includes both languages");
        Render(this, Path.Combine(directory, "problems-compact.png"));
        const int diagnostics = 3000;
        const int polls = 16;
        const string path = "src/diagnostics.txt";
        var text = string.Concat(Enumerable.Repeat("int long_identifier = another_identifier;\n", diagnostics));
        ShowSource(new SourceDocument(path, text, System.Text.Encoding.UTF8, "preview", false));
        var items = Enumerable.Range(1, diagnostics).Select(line => new BuildDiagnostic(path, line, 23, false, "preview")).ToArray();
        buildDiagnostics[path] = (text, items, "构建");
        RefreshDiagnosticMarkers();
        Check(problemRows.Length == diagnostics && diagnosticRenderer?.Markers.Count == diagnostics, "诊断列表与行内标记完整");
        var markers = diagnosticRenderer!.Markers;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < polls; i++)
        {
            RefreshDiagnosticMarkers();
        }
        var refreshMilliseconds = watch.Elapsed.TotalMilliseconds;
        var refreshBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Check(ReferenceEquals(markers, diagnosticRenderer.Markers) && refreshBytes < (long)diagnostics * polls * IntPtr.Size,
            "未变诊断轮询复用行内标记，不逐项分配对象");
        var first = activeEditor!;
        ShowSource(new SourceDocument("src/other.txt", text, System.Text.Encoding.UTF8, "preview", false));
        Check(problemRows.Length == diagnostics && diagnosticRenderer.Markers.Count == 0, "切换同内容文件后不串用标记");
        ShowDocument(first.Tab);
        Check(diagnosticRenderer.Markers.Count == diagnostics, "切回原文档恢复正确标记");
        diagnosticsPausedForDebug = true;
        RefreshDiagnosticMarkers();
        Check(diagnosticRenderer.Markers.Count == 0, "暂停分析后立即清除标记");
        diagnosticsPausedForDebug = false;
        RefreshDiagnosticMarkers();
        Check(diagnosticRenderer.Markers.Count == diagnostics, "恢复分析后重建标记");
        buildDiagnostics[path] = (text, [new(path, 2, 5, false, "changed")], "构建");
        RefreshDiagnosticMarkers();
        Check(diagnosticRenderer.Markers.Single().Diagnostic.Message == "changed", "构建批次更新后立即重定位");
        // 用内存诊断模拟同一文本上的增量发布，避免访问真实工程和语言进程。
        diagnosticDebounce.Stop();
        projectDirectory = directory;
        try
        {
            var batch = new CodeDiagnosticBatch(directory, path, text, 1,
                [new(new(new(0, 0), new(0, 3)), 1, "live", "preview", "")]);
            verilogBatches = [batch with { IsComplete = false }];
            RefreshDiagnosticMarkers();
            Check(problemRows.Length == 2, "不完整实时诊断保留构建诊断");
            verilogBatches = [batch];
            RefreshDiagnosticMarkers();
            Check(problemRows.Single().Message == "live" && diagnosticRenderer.Markers.Single().Length == 3,
                "完整实时诊断替代同文件的构建诊断");
            verilogBatches = [batch with { Text = text + " " }];
            RefreshDiagnosticMarkers();
            Check(problemRows.Single().Message == "changed", "正文不符的实时批次不可覆盖当前构建结果");
        }
        finally
        {
            projectDirectory = null;
            verilogBatches = [];
            ClearBuildDiagnostics();
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "performance.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            diagnostics,
            polls,
            refreshMilliseconds,
            refreshBytes
        }));
        await File.WriteAllTextAsync(Path.Combine(directory, "result.txt"), "PASS " + checks.Count + "\n" + string.Join('\n', checks));

        static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is T match)
                {
                    yield return match;
                }
                foreach (var descendant in Descendants<T>(child))
                {
                    yield return descendant;
                }
            }
        }
    }
}
