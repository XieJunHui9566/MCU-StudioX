namespace StudioX.Desktop;

using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using StudioX.Extensions.Abstractions;

/// <summary>把有界 JSON 控件数据映射为宿主控件；不解释 XAML、HTML 或插件界面代码。</summary>
internal sealed partial class PluginPanelRenderer(Func<string, JsonElement, Task> invoke, Action<string> diagnostic)
{
    private readonly Dictionary<string, object?> values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (TextBox Input, TextBlock Error)> numbers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> inputs = new(StringComparer.Ordinal);
    private readonly DataTemplate wrappedLabel = CreateLabelTemplate();
    private ScrollViewer? windowScroll;
    private bool enabled = true;
    private FrameworkElement? current;
    private readonly Dictionary<string, (string Definition, FrameworkElement View)> appearanceViews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Command, ProgrammerCalculatorView View)> calculatorViews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Command, PluginMcuConfigurationView View)> configurationViews = new(StringComparer.Ordinal);

    // 未显示的页签尚无可遍历的可视树，配置草稿和导航仍属于已创建的渲染器。
    internal IEnumerable<PluginMcuConfigurationView> ConfigurationViews => configurationViews.Values.Select(item => item.View);

    public Func<JsonElement, FrameworkElement>? CreateAppearanceView
    {
        get; set;
    }

    public Func<JsonElement, Task>? OpenProjectAsync
    {
        get; set;
    }
    public Func<string, JsonElement, Task<JsonElement>>? InvokeCalculatorAsync
    {
        get; set;
    }

    public FrameworkElement Render(PluginPanelDefinition panel)
    {
        var declaredInputs = new HashSet<string>(StringComparer.Ordinal);
        ValidateKinds(panel.Widgets, 0, declaredInputs);
        foreach (var stale in calculatorViews.Keys.Where(id => !declaredInputs.Contains(id)).ToArray())
        {
            calculatorViews.Remove(stale);
        }
        foreach (var stale in configurationViews.Keys.Where(id => !declaredInputs.Contains(id)).ToArray())
        {
            configurationViews.Remove(stale);
        }
        if (panel.Widgets is [{ Kind: "programmerCalculator" or "mcuConfiguration" } calculator])
        {
            current = RenderWidget(calculator, 0);
            current.IsEnabled = enabled;
            return current;
        }
        foreach (var stale in appearanceViews.Keys.Where(id => !declaredInputs.Contains(id)).ToArray())
        {
            appearanceViews.Remove(stale);
        }
        foreach (var stale in values.Keys.Where(id => !declaredInputs.Contains(id)).ToArray())
        {
            values.Remove(stale);
        }
        var focused = inputs.FirstOrDefault(pair => pair.Value.IsKeyboardFocusWithin);
        var selectionStart = focused.Value?.SelectionStart ?? 0;
        var selectionLength = focused.Value?.SelectionLength ?? 0;
        numbers.Clear();
        inputs.Clear();
        var border = new Border
        {
            Child = BuildPanel(panel),
            Padding = panel.Presentation == "window" ? new Thickness(18, 12, 18, 18) : new Thickness(0, 6, 0, 8),
            IsEnabled = enabled
        };
        border.PreviewMouseWheel += RelayScrollAtBoundary;
        if (focused.Key is not null && inputs.TryGetValue(focused.Key, out var nextInput))
        {
            // 发布的新统计不应打断正在输入的表单；控件替换后恢复同一个字段的光标。
            border.Loaded += (_, _) =>
            {
                if (enabled && current == border && border.IsVisible)
                {
                    nextInput.Focus();
                    nextInput.Select(Math.Min(selectionStart, nextInput.Text.Length), Math.Min(selectionLength, Math.Max(0, nextInput.Text.Length - selectionStart)));
                }
            };
        }
        current = border;
        if (panel.Presentation == "window")
        {
            // 普通独立工具窗没有工作台的滚动容器。刷新时复用容器，以保留当前查看位置。
            windowScroll ??= new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            windowScroll.Content = border;
            return windowScroll;
        }
        return border;
    }

    internal static DataTemplate CreateLabelTemplate()
    {
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        label.SetBinding(TextBlock.TextProperty, new Binding());
        return new DataTemplate { VisualTree = label };
    }

    private static void ValidateKinds(PluginPanelWidget[] widgets, int depth, HashSet<string> declaredInputs)
    {
        if (depth > 12)
        {
            throw new InvalidDataException("插件面板嵌套过深。");
        }
        foreach (var widget in widgets)
        {
            if (widget.Kind is not ("text" or "metric" or "table" or "tree" or "form" or "group" or
                "plot" or "chart" or "button" or "input" or "number" or "checkbox" or "select" or "projectLink" or "appearance" or "programmerCalculator" or "mcuConfiguration"))
            {
                throw new InvalidDataException("不支持的插件控件：" + widget.Kind);
            }
            if (widget.Kind is "input" or "number" or "checkbox" or "select" or "appearance" or "programmerCalculator" or "mcuConfiguration")
            {
                declaredInputs.Add(widget.Id);
            }
            ValidateKinds(widget.Children ?? [], depth + 1, declaredInputs);
        }
    }

    public void SetEnabled(bool value)
    {
        enabled = value;
        if (current is not null)
        {
            current.IsEnabled = value;
        }
    }

    private FrameworkElement RenderWidget(PluginPanelWidget widget, int depth)
    {
        if (depth > 12)
        {
            throw new InvalidDataException("插件面板嵌套过深。");
        }
        var kind = widget.Kind;
        if (kind == "mcuConfiguration")
        {
            var command = widget.CommandId ?? throw new InvalidDataException("配置视图缺少命令。");
            if (!configurationViews.TryGetValue(widget.Id, out var configuration) || configuration.Command != command)
            {
                configuration = (command, new PluginMcuConfigurationView(widget.Value!.Value, arguments => invoke(command, arguments), diagnostic));
                configurationViews[widget.Id] = configuration;
            }
            else
            {
                configuration.View.Update(widget.Value!.Value);
            }
            return configuration.View;
        }
        if (kind == "programmerCalculator")
        {
            if (!calculatorViews.TryGetValue(widget.Id, out var calculator) || calculator.Command != widget.CommandId)
            {
                var command = widget.CommandId ?? throw new InvalidDataException("计算器缺少交互命令。");
                calculator = (command, new ProgrammerCalculatorView(widget.Value!.Value, arguments => invoke(command, arguments), diagnostic));
                if (InvokeCalculatorAsync is { } calculate)
                {
                    calculator.View.InvokeCalculatorAsync = arguments => calculate(command, arguments);
                }
                calculatorViews[widget.Id] = calculator;
            }
            else
            {
                calculator.View.Update(widget.Value!.Value);
            }
            return calculator.View;
        }
        if (kind == "appearance")
        {
            var definition = widget.Value!.Value.GetRawText();
            if (!appearanceViews.TryGetValue(widget.Id, out var existing) || existing.Definition != definition)
            {
                existing = (definition, (CreateAppearanceView ?? throw new InvalidOperationException("当前宿主未提供外观插件入口。"))(widget.Value.Value));
                appearanceViews[widget.Id] = existing;
            }
            if (existing.View.Parent is Panel previous)
            {
                previous.Children.Remove(existing.View);
            }
            return existing.View;
        }
        if (kind is "form" or "group")
        {
            var group = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            if (!string.IsNullOrWhiteSpace(widget.Label))
            {
                group.Children.Add(Heading(widget.Label));
            }
            var children = widget.Children ?? [];
            var singleAction = kind == "form" && children.Count(child => child.Kind == "button") == 1;
            WrapPanel? actions = null;
            foreach (var child in children)
            {
                var element = RenderWidget(child, depth + 1);
                if (child.Kind == "button" && element is Button button)
                {
                    if (singleAction)
                    {
                        button.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
                    }
                    if (actions is null)
                    {
                        group.Children.Add(actions = new WrapPanel());
                    }
                    actions.Children.Add(element);
                }
                else
                {
                    actions = null;
                    group.Children.Add(element);
                }
            }
            return group;
        }
        if (kind == "tree")
        {
            var tree = new TreeView { MaxHeight = 260, Background = System.Windows.Media.Brushes.Transparent };
            tree.Items.Add(TreeNode(widget, depth));
            return tree;
        }
        if (kind == "table")
        {
            return Table(widget);
        }
        if (kind is "plot" or "chart")
        {
            var group = new StackPanel();
            group.Children.Add(Heading(widget.Label));
            group.Children.Add(new PluginPlotView(widget.Value) { Height = 190, Margin = new Thickness(0, 6, 0, 8) });
            return group;
        }
        if (kind is "button" or "projectLink")
        {
            var button = new Button { Content = widget.Label, ContentTemplate = wrappedLabel, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 8, 2) };
            button.Click += async (_, _) => await InvokeButtonAsync(widget);
            return button;
        }
        if (kind == "checkbox")
        {
            if (!values.ContainsKey(widget.Id))
            {
                values[widget.Id] = widget.Value?.ValueKind == JsonValueKind.True;
            }
            var check = new CheckBox { Content = widget.Label, ContentTemplate = wrappedLabel, IsChecked = values[widget.Id] as bool? ?? false, Margin = new Thickness(0, 8, 0, 0) };
            check.Checked += (_, _) => values[widget.Id] = true;
            check.Unchecked += (_, _) => values[widget.Id] = false;
            return check;
        }
        if (kind == "select")
        {
            return Select(widget);
        }
        if (kind is "input" or "number")
        {
            if (!values.ContainsKey(widget.Id))
            {
                values[widget.Id] = ValueText(widget.Value);
            }
            var input = new TextBox
            {
                Text = Convert.ToString(values[widget.Id], CultureInfo.InvariantCulture) ?? "",
                MaxLength = 4096,
                Margin = new Thickness(0, 5, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = 192
            };
            inputs[widget.Id] = input;
            input.TextChanged += (_, _) => values[widget.Id] = input.Text;
            var group = Labeled(widget.Label, input);
            if (input.Text.Contains('\n') || input.Text.Contains('\r'))
            {
                DecorateMultiline(group, input);
            }
            if (kind == "number")
            {
                var error = Text("请输入有效数值。");
                error.SetResourceReference(TextBlock.ForegroundProperty, "DiagnosticError");
                error.Visibility = Visibility.Collapsed;
                input.TextChanged += (_, _) => error.Visibility = Visibility.Collapsed;
                group.Children.Add(error);
                numbers[widget.Id] = (input, error);
            }
            return group;
        }
        if (kind is "text" or "metric")
        {
            return ValueDisplay(widget);
        }
        throw new InvalidDataException("不支持的插件控件：" + kind);
    }

    private async Task InvokeButtonAsync(PluginPanelWidget widget)
    {
        if (!enabled || widget.Kind != "projectLink" && widget.CommandId is not { Length: > 0 })
        {
            return;
        }
        try
        {
            if (widget.Kind == "projectLink")
            {
                await (OpenProjectAsync ?? throw new InvalidOperationException("当前宿主未提供工程打开入口。"))(widget.Value!.Value);
                return;
            }
            var submitted = new Dictionary<string, object?>(values, StringComparer.Ordinal);
            foreach (var (id, (input, error)) in numbers)
            {
                if (!double.TryParse(input.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
                {
                    error.Visibility = Visibility.Visible;
                    input.Focus();
                    (input.Parent as FrameworkElement)?.BringIntoView();
                    throw new ArgumentException("请输入有效数值：" + id);
                }
                submitted[id] = number;
            }
            await invoke(widget.CommandId!, JsonSerializer.SerializeToElement(new
            {
                widgetId = widget.Id,
                values = submitted
            }));
        }
        catch (Exception error)
        {
            diagnostic(error.ToString());
        }
    }

    private FrameworkElement Select(PluginPanelWidget widget)
    {
        var options = new List<PluginSelectOption>();
        JsonElement? selected = null;
        var value = widget.Value;
        if (value is { ValueKind: JsonValueKind.Object } objectValue)
        {
            if (objectValue.TryGetProperty("selected", out var current))
            {
                selected = current;
            }
            if (objectValue.TryGetProperty("options", out var list))
            {
                value = list;
            }
        }
        if (value is { ValueKind: JsonValueKind.Array } array)
        {
            foreach (var option in array.EnumerateArray())
            {
                if (option.ValueKind == JsonValueKind.Object && option.TryGetProperty("value", out var raw))
                {
                    options.Add(new PluginSelectOption(option.TryGetProperty("label", out var label) ? ValueText(label) : ValueText(raw), raw.Clone()));
                }
                else
                {
                    options.Add(new PluginSelectOption(ValueText(option), option.Clone()));
                }
            }
        }
        var picker = new ComboBox { ItemsSource = options, DisplayMemberPath = nameof(PluginSelectOption.Label), Margin = new Thickness(0, 4, 0, 0) };
        picker.SetBinding(FrameworkElement.ToolTipProperty, new Binding("SelectedItem.Label") { Source = picker });
        // 保留原始 JSON 类型，选项刷新后不能把已移除的值继续交给插件。
        PluginSelectOption? Match(JsonElement choice) => options.FirstOrDefault(option => JsonElement.DeepEquals(option.Value, choice));
        var previous = values.GetValueOrDefault(widget.Id) is JsonElement saved ? Match(saved) : null;
        picker.SelectedItem = previous ?? (selected is { } initial ? Match(initial) : null) ?? options.FirstOrDefault();
        StoreSelection();
        picker.SelectionChanged += (_, _) => StoreSelection();
        return Labeled(widget.Label, picker);

        void StoreSelection()
        {
            if (picker.SelectedItem is PluginSelectOption choice)
            {
                values[widget.Id] = choice.Value;
            }
            else
            {
                values.Remove(widget.Id);
            }
        }
    }

    private static FrameworkElement Table(PluginPanelWidget widget)
    {
        var rows = widget.Value is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray().Take(60).ToArray() : [];
        const int maxColumns = 32;
        var columns = widget.Columns?.Take(maxColumns).ToArray() ??
            rows.Where(row => row.ValueKind == JsonValueKind.Object).SelectMany(row => row.EnumerateObject())
                .Select(item => item.Name).Distinct(StringComparer.Ordinal).Take(maxColumns).ToArray();
        var columnCount = columns.Length > 0 ? columns.Length : Math.Clamp(
            rows.Where(row => row.ValueKind == JsonValueKind.Array).Select(row => row.GetArrayLength()).DefaultIfEmpty().Max(), 1, maxColumns);
        var grid = new Grid { Margin = new Thickness(0, 5, 0, 5), MinWidth = 120 * columnCount };
        var scroll = new ScrollViewer
        {
            Content = grid,
            MaxHeight = 260,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        grid.SetBinding(FrameworkElement.WidthProperty, new Binding(nameof(ScrollViewer.ViewportWidth)) { Source = scroll });
        for (var column = 0; column < columnCount; column++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
        }
        AddRow(columns, 0, true);
        for (var row = 0; row < rows.Length; row++)
        {
            var item = rows[row];
            var cells = item.ValueKind == JsonValueKind.Array
                ? item.EnumerateArray().Take(columnCount).Select(cell => ValueText(cell)).ToArray()
                : columns.Select(name => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var cell) ? ValueText(cell) : "").ToArray();
            AddRow(cells, row + 1, false);
        }
        var body = new StackPanel();
        body.Children.Add(Heading(widget.Label));
        body.Children.Add(scroll);
        if (widget.Value is { ValueKind: JsonValueKind.Array } all && all.GetArrayLength() > rows.Length)
        {
            body.Children.Add(Text($"已显示 {rows.Length}/{all.GetArrayLength()} 行。"));
        }
        return body;

        void AddRow(string[] cells, int row, bool heading)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var column = 0; column < Math.Min(cells.Length, grid.ColumnDefinitions.Count); column++)
            {
                var cell = Text(cells[column], heading);
                cell.Margin = default;
                cell.Padding = new Thickness(8, 5, 8, 5);
                if (heading || row % 2 == 0)

                {
                    cell.SetResourceReference(TextBlock.BackgroundProperty, heading ? "Panel" : "PaneSurface");
                }
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }
    }

    private static TreeViewItem TreeNode(PluginPanelWidget widget, int depth)
    {
        if (depth > 12)
        {
            throw new InvalidDataException("插件树嵌套过深。");
        }
        var node = new TreeViewItem { Header = widget.Label, IsExpanded = depth < 2 };
        foreach (var child in widget.Children ?? [])
        {
            node.Items.Add(TreeNode(child, depth + 1));
        }
        return node;
    }

    private static StackPanel Labeled(string label, FrameworkElement content)
    {
        var group = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(content, label);
        group.Children.Add(Text(label));
        group.Children.Add(content);
        return group;
    }

    private static TextBlock Text(string value, bool heading = false)
    {
        var result = new TextBlock
        {
            Text = value.Length <= 4096 ? value : value[..4096] + "…",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal,
            Margin = new Thickness(0, 4, 0, 0)
        };
        result.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        return result;
    }

    private static string ValueText(JsonElement? value) => value is null ? "" : value.Value.ValueKind switch
    {
        JsonValueKind.String => value.Value.GetString() ?? "",
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => value.Value.GetRawText()
    };

    private sealed record PluginSelectOption(string Label, JsonElement Value);
}
