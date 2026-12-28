namespace StudioX.Desktop;

using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Application.CodeIntelligence;

public partial class MainWindow
{
    private async Task<object> CheckOutlineRenderingAsync(string directory, ThemeDefinition custom, Action<bool, string> check)
    {
        // 注入等价的语言服务返回值，测量 WPF 的重建和实际布局，排除外部语言进程和磁盘的影响。
        const int count = 2_800;
        var symbols = Enumerable.Range(0, count).Select(index =>
        {
            var range = new CodeRange(new(index, 4), new(index, 17));
            return new CodeDocumentSymbol($"velocity_{index:D4}", "int", 13, range, range, []);
        }).ToArray();
        var source = string.Concat(symbols.Select(symbol => $"int {symbol.Name};\n"));
        ShowSource(new SourceDocument("src/outline.c", source, Encoding.UTF8, "preview", false));
        diagnosticDebounce.Stop();
        ApplyTheme(ThemeService.Dark);
        SetOutlineVisible(true, false);
        UpdateLayout();
        outlineDocument = SourceEditor.Document;
        outlineVersion = outlineDocument.Version;
        outlineText = outlineDocument.Text;
        outlineSymbols = symbols[..10];
        RenderOutline();
        OutlineTree.IsEnabled = true;
        UpdateLayout();
        check(OutlineTree.IsVisible && OutlineTree.ActualHeight > 100, "文件结构在工作区内完成布局");
        outlineSymbols = symbols;
        var samples = new List<object>();
        void Measure(string query, int expected)
        {
            var started = Stopwatch.GetTimestamp();
            var before = GC.GetAllocatedBytesForCurrentThread();
            if (OutlineSearch.Text == query)
            {
                RenderOutline();
            }
            else
            {
                OutlineSearch.Text = query;
            }
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            UpdateLayout();
            var layoutMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var layoutBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            samples.Add(new
            {
                query,
                expected,
                elapsed,
                allocated,
                layoutMs,
                layoutBytes
            });
            check(expected == 0 ? OutlineTree.Items.Count == 0 : OutlineStatus.Text.StartsWith($"{expected} 个"),
                $"大纲筛选“{query}”得到 {expected} 个符号");
            if (expected == count)

            {
                check(layoutBytes < 16 * 1024 * 1024, "大纲全匹配时分配量受控");
            }
            if (expected == 0)

            {
                check(allocated < 2 * 1024 * 1024, "无匹配时不会为每个候选符号创建控件");
            }
        }
        Measure("", count);
        Measure("Velocity_", count);
        Measure("velocity_1", 1_000);
        Measure("velocity_27", 100);
        Measure("missing_name", 0);
        OutlineSearch.Clear();
        UpdateLayout();
        Render(this, Path.Combine(directory, "outline.png"));
        var group = (TreeViewItem)OutlineTree.ItemContainerGenerator.ContainerFromIndex(0);
        check(group.IsExpanded && group.Items.Count == count &&
              group.ItemContainerGenerator.ContainerFromIndex(0) is TreeViewItem &&
              group.ItemContainerGenerator.ContainerFromIndex(count - 1) is null,
            "可见行已有容器，屏幕外最后一行尚未实例化");
        ScrollViewer? FindScroll(DependencyObject owner)
        {
            if (owner is ScrollViewer viewer)
            {
                return viewer;
            }
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(owner); i++)
            {
                if (FindScroll(VisualTreeHelper.GetChild(owner, i)) is { } match)
                {
                    return match;
                }
            }
            return null;
        }
        var scroll = FindScroll(OutlineTree)!;
        scroll.ScrollToBottom();
        await Dispatcher.InvokeAsync(() =>
        {
        }, DispatcherPriority.ContextIdle);
        UpdateLayout();
        var last = group.ItemContainerGenerator.ContainerFromIndex(count - 1) as TreeViewItem;
        check(last?.DataContext is EditorOutlineNode { Symbol: { } current } && current == symbols[^1] &&
              AutomationProperties.GetName(last).Contains("velocity_2799") && last.ToolTip.ToString()!.Contains("2800"),
            "滚动到底后容器显示当前符号的名称、提示和行号");
        last!.IsSelected = true;
        await NavigateOutlineAsync(((EditorOutlineNode)OutlineTree.SelectedItem).Symbol!);
        check(SourceEditor.TextArea.Caret.Line == count, "选择最后一项能跳转到文档末尾");

        const string dts = "/dts-v1/;\n/ {\n    leds {\n        led0 {\n            label = \"status\";\n        };\n    };\n    serial {\n        baud = <115200>;\n    };\n};\n";
        ShowSource(new SourceDocument("src/outline.dts", dts, Encoding.UTF8, "preview", false));
        diagnosticDebounce.Stop();
        // 等标签装载和编辑器可见性回调完成，再主动执行本应在停笔后触发的刷新。
        await Dispatcher.InvokeAsync(() =>
        {
        }, DispatcherPriority.ContextIdle);
        outlineTimer.Stop();
        await RefreshOutlineAsync();
        if (OutlineTree.Items.Count == 0)

        {
            throw new InvalidOperationException($"DTS 大纲未生成：{OutlineStatus.Text} {OutlineStatus.ToolTip}");
        }
        EditorOutlineNode Root() => ((EditorOutlineNode)OutlineTree.Items[0]).Children.Single();
        check(Root().IsExpanded && Root().Children.Count == 2, "设备树根节点默认展开并保留两个分支");
        OutlineSearch.Text = "label";
        var led = Root().Children.Single();
        var property = led.Children.Single().Children.Single();
        check(led is { IsExpanded: true, Label: "leds" } && property.Label == "label", "搜索属性时展示命中项及祖先链");
        OutlineSearch.Clear();
        check(Root().Children.Count == 2 && Root().Children[0].IsExpanded, "清除筛选后保留展开状态并恢复相邻分支");
        foreach (var theme in new[] { ThemeService.Light, custom })
        {
            ApplyTheme(theme);
            if (theme == custom)
            {
                Resources["WorkbenchFontSize"] = 18.0;
            }
            UpdateLayout();
            Render(this, Path.Combine(directory, "outline-" + theme.Id + ".png"));
        }
        var document = SourceEditor.Document;
        document.Insert(0, "// changed\n");
        try
        {
            SourceEditor.CaretOffset = 0;
            await NavigateOutlineAsync(property.Symbol!);
            check(!OutlineTree.IsEnabled && SourceEditor.CaretOffset == 0, "正文修改后旧大纲不能跳转");
        }
        finally
        {
            document.UndoStack.Undo();
            diagnosticDebounce.Stop();
            outlineTimer.Stop();
        }
        check(document.Text == dts && activeEditor is { IsDirty: false }, "隔离预览不留下未保存修改");
        return samples;
    }
}
