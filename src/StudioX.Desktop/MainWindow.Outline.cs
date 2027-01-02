namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Document;
using StudioX.Application.CodeIntelligence;

public partial class MainWindow
{
    private readonly DispatcherTimer outlineTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private CancellationTokenSource? outlineCancellation;
    private Task outlineTask = Task.CompletedTask;
    private long outlineRevision;
    private TextDocument? outlineDocument;
    private ITextSourceVersion? outlineVersion;
    private bool OutlineIsCurrent => outlineDocument != null && outlineDocument == SourceEditor.Document &&
        outlineDocument.Version == outlineVersion;
    private readonly Dictionary<CodeDocumentSymbol, EditorOutlineNode> outlineFunctions = new(ReferenceEqualityComparer.Instance);
    private string outlineText = "";
    private IReadOnlyList<CodeDocumentSymbol> outlineSymbols = [];
    private double savedOutlineWidth = 270;
    private bool outlinePreferred = true;
    private readonly HashSet<CancellationTokenSource> outlineDetailRequests = [];

    private void InitializeOutline()
    {
        OutlineTree.AddHandler(TreeViewItem.ExpandedEvent, new RoutedEventHandler(OutlineFunction_Expanded));
        outlineTimer.Tick += (_, _) =>
        {
            outlineTimer.Stop();
            outlineTask = RefreshOutlineAsync();
        };
        SourceEditor.IsVisibleChanged += (_, _) => QueueOutlineRefresh(clear: true);
        EditorSurface.SizeChanged += (_, args) =>
        {
            if (!args.WidthChanged)
            {
                return;
            }
            FitEditorActions();
            OutlineColumn.MaxWidth = Math.Clamp(EditorSurface.ActualWidth - 364, 190, 480);
            var visible = outlinePreferred && !aiCollapsedOutline && EditorSurface.ActualWidth >= 650;
            if (visible != (OutlinePanel.Visibility == Visibility.Visible))
            {
                SetOutlineVisible(visible, false);
            }
        };
    }

    private void CancelOutline()
    {
        outlineTimer.Stop();
        outlineRevision++;
        outlineFunctions.Clear();
        outlineCancellation?.Cancel();
        foreach (var request in outlineDetailRequests)
        {
            request.Cancel();
        }
    }

    private void QueueOutlineRefresh(bool clear = false)
    {
        if (OutlineTree is null)
        {
            return;
        }
        CancelOutline();
        OutlineTree.IsEnabled = false;
        if (clear || activeEditor?.Buffer != outlineDocument)
        {
            outlineSymbols = [];
            outlineDocument = null;
            outlineText = "";
            outlineVersion = null;
            OutlineTree.ItemsSource = null;
        }
        OutlineFileName.Text = activeDocument is { } source ? Path.GetFileName(source.RelativePath) : "";
        OutlineFileName.ToolTip = activeDocument?.RelativePath;
        var language = CodeLanguage.ForFile(activeDocument?.RelativePath ?? "");
        var devicetree = language == "Devicetree";
        var markdown = language == "Markdown";
        var verilog = IsVerilogDocument;
        var localOutline = devicetree || verilog || markdown;
        OutlineToggle.ToolTip = markdown ? "显示 / 隐藏文档标题" : "显示 / 隐藏当前文件的函数与变量";
        OutlineSearchHint.Text = markdown ? "搜索标题…" : verilog ? "搜索模块 / 信号…" : devicetree ? "搜索节点 / 属性…" : "搜索函数 / 全局变量…";
        OutlineSearch.ToolTip = markdown ? "按标题筛选章节" : verilog ? "筛选模块、端口、信号、参数或宏" : devicetree ? "筛选当前设备树源文件中的节点和属性" : "筛选函数、全局变量和类型；展开函数查看局部变量";
        AutomationProperties.SetName(OutlineSearch, markdown ? "搜索文档标题" : verilog ? "搜索模块或信号" : devicetree ? "搜索设备树节点或属性" : "搜索函数或全局变量");
        AutomationProperties.SetName(OutlineTree, markdown ? "Markdown 标题层级" : verilog ? "当前文件的 Verilog 模块和信号" : devicetree ? "当前设备树源文件节点与属性" : "当前文件函数与变量");
        if (closing || activeDocument is null || !IsActiveSourceTab || OutlinePanel.Visibility != Visibility.Visible)
        {
            OutlineStatus.Text = "打开源码文件查看结构";
            return;
        }
        if (!localOutline && !CodeIntelligenceService.Supports(activeDocument.RelativePath))
        {
            OutlineStatus.Text = "当前文件类型暂不提供函数与变量列表";
            return;
        }
        if (!localOutline && !services.Intelligence.IsReady)
        {
            OutlineStatus.Text = "语言服务尚未就绪";
            return;
        }
        OutlineStatus.Text = devicetree ? "正在读取当前 DTS 源文件节点…" : "正在更新文件结构…";
        outlineTimer.Start();
    }

    private async Task RefreshOutlineAsync()
    {
        if (closing || activeEditor is not { } session || DocumentTabs(session).SelectedItem != session.Tab)
        {
            return;
        }
        var path = session.Source.RelativePath;
        var language = CodeLanguage.ForFile(path);
        var devicetree = language == "Devicetree";
        var markdown = language == "Markdown";
        var verilog = VerilogAssistanceService.Supports(path);
        var localOutline = devicetree || verilog || markdown;
        if (!localOutline && !services.Intelligence.IsReady)
        {
            return;
        }
        var revision = outlineRevision;
        var document = session.Buffer;
        var version = document.Version;
        var text = document.Text;
        CodeDocumentSnapshot[] snapshots = localOutline ? [] : CaptureCodeDocuments();
        var cancellation = new CancellationTokenSource();
        outlineCancellation = cancellation;
        bool Current() => !closing && !cancellation.IsCancellationRequested && revision == outlineRevision &&
            activeEditor == session && SourceEditor.Document == document && document.Version == version;
        try
        {
            // 解析和语言请求都在后台；过期返回不能覆盖已切换文件或更新后的缓冲区。
            var symbols = devicetree
                ? await Task.Run(() => DevicetreeOutlineParser.Parse(text, cancellation.Token), cancellation.Token)
                : markdown ? await Task.Run(() => MarkdownOutlineParser.Parse(text, cancellation.Token), cancellation.Token)
                : verilog ? await Task.Run(() => VerilogAssistanceService.Outline(text, cancellation.Token), cancellation.Token)
                : await Task.Run(() => services.Intelligence.DocumentSymbolsAsync(path, text, cancellation.Token, snapshots), cancellation.Token);
            if (!Current())
            {
                return;
            }
            outlineDocument = document;
            outlineVersion = version;
            outlineText = text;
            outlineSymbols = symbols;
            RenderOutline();
            OutlineTree.IsEnabled = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (Current())
            {
                OutlineStatus.Text = "文件结构暂不可用，编辑或重新展开后重试";
                OutlineStatus.ToolTip = ex.Message;
                await RecordAnalysisFailureAsync("文件结构", ex);
            }
        }
        finally
        {
            if (outlineCancellation == cancellation)
            {
                outlineCancellation = null;
            }
            cancellation.Dispose();
        }
    }

    private void OutlineSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (OutlineTree is not null && OutlineIsCurrent && OutlineTree.IsEnabled)
        {
            RenderOutline();
        }
    }

    private void RenderOutline()
    {
        var query = OutlineSearch.Text.Trim();
        var language = CodeLanguage.ForFile(activeDocument?.RelativePath ?? "");
        var devicetree = language == "Devicetree";
        var markdown = language == "Markdown";
        var verilog = IsVerilogDocument;
        var expanded = new HashSet<string>();
        void Remember(IEnumerable<EditorOutlineNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.IsExpanded && node.ExpansionKey is { } key)
                {
                    expanded.Add(key);
                }
                if (node.Children.Count > 0)
                {
                    Remember(node.Children);
                }
            }
        }
        if (OutlineTree.ItemsSource is IEnumerable<EditorOutlineNode> previous)
        {
            Remember(previous);
        }

        var displayed = 0;
        var truncated = false;
        var groups = markdown ? new[] { ("标题", 2) } : verilog ? new[] { ("模块 / 宏", 2), ("信号", 1), ("函数 / 任务", 0) } : devicetree ? new[] { ("节点", 2), ("属性", 1) } : new[] { ("函数", 0), ("变量", 1), ("类型与其他", 2) };
        var roots = new List<EditorOutlineNode>(groups.Length);
        foreach (var (label, group) in groups)
        {
            var children = new List<EditorOutlineNode>();
            foreach (var symbol in outlineSymbols)
            {
                if (OutlineGroup(symbol.Kind) != group)
                {
                    continue;
                }
                if (MakeItem(symbol, "", false) is { } item)
                {
                    children.Add(item);
                }
                if (truncated)
                {
                    break;
                }
            }
            if (markdown)
            {
                roots.AddRange(children);
            }
            else if (children.Count > 0)

            {
                roots.Add(new($"{label} ({children.Count})", children)
                {
                    IsExpanded = true,
                    IsGroup = true
                });
            }
            if (truncated)
            {
                break;
            }
        }
        // 只投影数据。直接往 Items 里塞 TreeViewItem 会绕过容器虚拟化，筛选一次就要构造数千套控件。
        OutlineTree.ItemsSource = roots;
        OutlineStatus.ToolTip = null;
        OutlineStatus.Text = displayed == 0
            ? markdown ? query.Length > 0 ? "没有匹配的标题" : "当前文档没有标题" :
                query.Length > 0 ? (devicetree ? "没有匹配的节点或属性" : "没有匹配的函数或变量") :
                (devicetree ? "当前源文件没有可显示的设备树节点" : "当前文件没有可显示的声明")
            : $"{displayed} 个{(markdown ? "标题" : devicetree ? "节点/属性" : "符号")} · 单击跳转" +
                (activeEditor?.IsDirty == true ? " · 含未保存修改" : "") + (truncated ? " · 仅显示前 3000 项" : "");

        EditorOutlineNode? MakeItem(CodeDocumentSymbol symbol, string parentKey, bool include)
        {
            var matches = include || query.Length == 0 ||
                symbol.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                symbol.Detail.Contains(query, StringComparison.OrdinalIgnoreCase);
            if (!matches && symbol.Children.Count == 0)
            {
                return null;
            }
            if (displayed >= 3000)
            {
                truncated = true;
                return null;
            }
            // 先给父节点留出名额；筛选后没有命中子项时退还。深层嵌套也不会突破显示上限。
            displayed++;
            var function = symbol.Kind is 6 or 9 or 12;
            var needsVariables = !verilog && function && symbol.Children.Count == 0;
            if (needsVariables && outlineFunctions.TryGetValue(symbol, out var existing))
            {
                return existing;
            }
            var key = symbol.Children.Count > 0 || needsVariables
                ? markdown ? $"heading/{symbol.SelectionRange.Start.Line}" : $"{parentKey}/{symbol.Kind}:{symbol.Name}" : null;
            List<EditorOutlineNode>? children = null;
            if (symbol.Children.Count > 0)
            {
                foreach (var child in symbol.Children)
                {
                    if (MakeItem(child, key!, matches) is { } row)
                    {
                        (children ??= []).Add(row);
                    }
                    if (truncated)
                    {
                        break;
                    }
                }
                if (!matches && children is null)
                {
                    displayed--;
                    return null;
                }
            }
            if (needsVariables)
            {
                children = [new("展开查看参数与局部变量")];
            }
            return new(symbol.Name, children)
            {
                Symbol = symbol,
                ExpansionKey = key,
                NeedsVariables = needsVariables,
                IsExpanded = key != null && (((devicetree || verilog || markdown) && parentKey.Length == 0) ||
                    (!function && query.Length > 0) || expanded.Contains(key))
            };
        }
    }

    private static int OutlineGroup(int kind) => kind is 6 or 9 or 12 ? 0 : kind is 7 or 8 or 13 or 14 or 256 ? 1 : 2;

    private async void OutlineTree_MouseUp(object sender, MouseButtonEventArgs e)
    {
        // 折叠箭头只展开列表，点击条目文字才跳转。
        for (var node = e.OriginalSource as DependencyObject; node is not null && node != OutlineTree; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ToggleButton)
            {
                return;
            }
            if (node is TreeViewItem { DataContext: EditorOutlineNode { Symbol: { } symbol } })
            {
                e.Handled = true;
                await NavigateOutlineAsync(symbol);
                return;
            }
        }
    }
    private async void OutlineTree_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && OutlineTree.SelectedItem is EditorOutlineNode { Symbol: { } symbol })
        {
            e.Handled = true;
            await NavigateOutlineAsync(symbol);
        }
    }
    private Task NavigateOutlineAsync(CodeDocumentSymbol symbol)
    {
        if (!OutlineTree.IsEnabled || activeDocument is null || !OutlineIsCurrent)
        {
            return Task.CompletedTask;
        }
        var path = activeDocument.RelativePath;
        return RunAsync(token => JumpToCodeAsync(new(path, symbol.SelectionRange, path), token));
    }

    private async void OutlineFunction_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem { DataContext: EditorOutlineNode { NeedsVariables: true, Symbol: { } function } node } ||
            closing || activeDocument is null || !OutlineIsCurrent || !OutlineTree.IsVisible)
        {
            return;
        }
        // 局部变量属于这版文档中的函数。筛选、折叠和滚动可回收容器，不能把异步结果写回容器。
        node.NeedsVariables = false;
        outlineFunctions[function] = node;
        var revision = outlineRevision;
        var path = activeDocument.RelativePath;
        var text = outlineText;
        var snapshots = CaptureCodeDocuments();
        using var cancellation = new CancellationTokenSource();
        outlineDetailRequests.Add(cancellation);
        node.SetChildren([new("正在读取局部变量…")]);
        bool Current() => !closing && !cancellation.IsCancellationRequested && revision == outlineRevision && OutlineIsCurrent;
        try
        {
            var variables = await Task.Run(() => services.Intelligence.FunctionVariablesAsync(path, text, function.Range, cancellation.Token, snapshots), cancellation.Token);
            if (!Current())
            {
                return;
            }
            node.SetChildren(variables.Count == 0 ? [new("没有参数或局部变量")] :
                variables.Select(variable => new EditorOutlineNode(variable.Name) { Symbol = variable, IsLocal = true }).ToArray());
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (Current())
            {
                node.SetChildren([new("局部变量暂不可用", hint: ex.Message)]);
                node.NeedsVariables = true;
                await RecordAnalysisFailureAsync("局部变量", ex);
            }
        }
        finally
        {
            outlineDetailRequests.Remove(cancellation);
        }
    }

    private void ToggleOutline_Click(object sender, RoutedEventArgs e)
    {
        aiCollapsedOutline = false;
        SetOutlineVisible(OutlinePanel.Visibility != Visibility.Visible);
    }

    private void SetOutlineVisible(bool visible, bool remember = true)
    {
        if (remember)
        {
            outlinePreferred = visible;
        }
        var hide = !visible;
        if (hide && OutlineColumn.Width.Value > 0)
        {
            savedOutlineWidth = Math.Max(190, OutlineColumn.Width.Value);
        }
        OutlineColumn.Width = new GridLength(hide ? 0 : savedOutlineWidth);
        OutlineSplitterColumn.Width = new GridLength(hide ? 0 : 4);
        OutlinePanel.Visibility = OutlineSplitter.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        QueueOutlineRefresh();
    }
}
