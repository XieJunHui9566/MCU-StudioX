namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using StudioX.Engine;

/// <summary>单个封装脚的功能菜单；只报告用户选择，不修改工程或访问设备。</summary>
internal sealed class Ag32PinFunctionMenu : ContextMenu
{
    private readonly MenuItem emptyItem = new() { Header = "没有匹配的功能", IsEnabled = false };
    private readonly ILookup<string, Ag32PinAssignment> assigned;
    private readonly int pinNumber;
    private readonly Action<Ag32PinFunction?> choose;
    private bool dismissed;

    internal TextBox SearchBox { get; } = new() { MinWidth = 176, ToolTip = "搜索 GPIO、UART、SPI 或 Verilog 端口名" };
    internal MenuItem ResetItem { get; } = new() { Header = new TextBlock { Text = "清除分配（Reset_State）" } };

    internal Ag32PinFunctionMenu(FrameworkElement anchor, Ag32PackagePin pin, Ag32PinFunction[] functions,
        IReadOnlyList<Ag32PinAssignment> assignments, bool editable, Action<Ag32PinFunction?> choose, Action? openAnalog = null)
    {
        this.choose = choose;
        pinNumber = pin.Number;
        assigned = assignments.ToLookup(assignment => assignment.Function, StringComparer.Ordinal);
        SetResourceReference(StyleProperty, "CodeContextMenu");
        PlacementTarget = anchor;
        Placement = PlacementMode.Right;
        MinWidth = 285;
        MaxWidth = 370;
        MaxHeight = 460;
        Items.Add(new MenuItem { Header = new TextBlock { Text = $"PIN {pin.Number}", FontWeight = FontWeights.SemiBold }, IsEnabled = false });
        if (openAnalog is not null)
        {
            var analog = new MenuItem { Header = "查看模拟通道…" };
            analog.Click += (_, _) =>
            {
                if (!dismissed)
                {
                    Dismiss();
                    openAnalog();
                }
            };
            Items.Add(analog);
        }
        if (!pin.CanAssign || !editable)
        {
            var message = pin.FixedPin is { } fixedPin ? $"{fixedPin.Name} · {fixedPin.Description} · 固定连接"
                : pin.CanAssign ? "当前 VE 为只读，请在文本编辑器修改" : "保留引脚 · 不可分配";
            Items.Add(new MenuItem { Header = message, IsEnabled = false });
            return;
        }

        ResetItem.IsEnabled = assignments.Any(assignment => assignment.PinNumber == pin.Number);
        ResetItem.Click += (_, _) => Select(null);
        Items.Add(ResetItem);
        Items.Add(new Separator());
        var search = new DockPanel();
        search.Children.Add(new TextBlock { Text = "搜索", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        System.Windows.Automation.AutomationProperties.SetName(SearchBox, "搜索引脚功能");
        search.Children.Add(SearchBox);
        Items.Add(new MenuItem { Header = search, StaysOpenOnClick = true, Focusable = false, Padding = new Thickness(8, 4, 8, 8) });
        // 目录包含所有外设和 Verilog 总线的每一位。只为当前视口生成带说明的菜单行。
        ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        VirtualizingPanel.SetIsVirtualizing(this, true);
        VirtualizingPanel.SetScrollUnit(this, ScrollUnit.Pixel);
        VirtualizingPanel.SetCacheLength(this, new VirtualizationCacheLength(0.25));
        var rows = Items.Cast<object>().Concat(functions.OrderBy(f => f.Name, StringComparer.Ordinal)).Append(emptyItem).ToArray();
        Items.Clear();
        ItemsSource = rows;
        emptyItem.Visibility = Visibility.Collapsed;
        SearchBox.TextChanged += (_, _) => Filter();
        SearchBox.PreviewKeyDown += Search_KeyDown;
        Opened += (_, _) => FocusSearch();
    }

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (element is not MenuItem row || item is not Ag32PinFunction function)
        {
            return;
        }
        var occupied = assigned[function.Name];
        var current = occupied.Any(assignment => assignment.PinNumber == pinNumber);
        var elsewhere = occupied.Where(assignment => assignment.PinNumber != pinNumber).Select(assignment => $"PIN_{assignment.PinNumber}").ToArray();
        // 使用 TextBlock 保留 GPIO 名称中的下划线，避免被菜单访问键语法吞掉。
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = Ag32PinFunctionLabels.Display(function.Name), FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal });
        if (current || elsewhere.Length != 0)
        {
            var note = new TextBlock
            {
                Text = (current ? "当前分配" : "") + (elsewhere.Length == 0 ? "" : (current ? " · " : "") + string.Join("、", elsewhere) + " 已使用")
            };
            note.SetResourceReference(TextBlock.FontSizeProperty, "WorkbenchCaptionSize");
            note.SetResourceReference(TextBlock.ForegroundProperty, elsewhere.Length == 0 ? "RunColor" : "ErrorColor");
            header.Children.Add(note);
        }
        row.Header = header;
        row.Tag = function;
        row.Padding = new Thickness(10, 4, 10, 4);
        row.ToolTip = $"{function.Name} · {function.Direction}\n内部资源：{function.SharedGpio ?? "独立功能"}"
            + (Ag32PinFunctionLabels.Description(function.Name) is { } description ? "\n" + description : "")
            + (elsewhere.Length == 0 ? "" : "\n再次分配后会显示冲突，需要移除重复分配。");
        row.Click -= Function_Click;
        row.Click += Function_Click;
    }

    private void Function_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: Ag32PinFunction function })
        {
            Select(function);
        }
    }

    internal void Dismiss()
    {
        dismissed = true;
        IsOpen = false;
    }

    private void Select(Ag32PinFunction? function)
    {
        // WPF 先关闭菜单，再派发 Click；只拒绝被页面主动撤销的菜单，不能用 IsOpen 判断选择是否有效。
        if (dismissed)
        {
            return;
        }
        Dismiss();
        choose(function);
    }

    private void Filter()
    {
        var query = SearchBox.Text.Trim();
        var focused = SearchBox.IsKeyboardFocusWithin;
        Items.Filter = row => row is not Ag32PinFunction function ||
            Ag32PinFunctionLabels.Display(function.Name).Contains(query, StringComparison.OrdinalIgnoreCase);
        emptyItem.Visibility = Items.OfType<Ag32PinFunction>().Any() ? Visibility.Collapsed : Visibility.Visible;
        if (focused && !SearchBox.IsKeyboardFocusWithin)
        {
            FocusSearch();
        }
    }

    private void FocusSearch()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (IsOpen)
            {
                SearchBox.Focus();
            }
        }));
    }

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Down or Key.Enter))
        {
            return;
        }
        e.Handled = true;
        // 选项在下一次布局时才生成，连续输入和按回车也要能选到最新匹配项。
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (IsOpen && Items.OfType<Ag32PinFunction>().FirstOrDefault() is { } first)

            {
                (ItemContainerGenerator.ContainerFromItem(first) as MenuItem)?.Focus();
            }
        }));
    }
}
