namespace StudioX.Desktop;

using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using StudioX.Application.Plugins;
using StudioX.Extensions.Abstractions;
using StudioX.Foundation;

internal sealed class PluginSettingsWindow : Window
{
    private sealed record Field(PluginSettingDefinition Declaration, Border Row, Control Editor, StackPanel Input, TextBlock Error);
    private readonly List<Field> fields = [];
    private readonly TextBlock empty = new() { Margin = new Thickness(14), TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel rows = new();
    private readonly TextBox search = new() { Padding = new Thickness(8, 5, 36, 5), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    public IReadOnlyDictionary<string, JsonElement>? Values
    {
        get; private set;
    }

    public PluginSettingsWindow(string title, PluginSettingDefinition[] definitions, IReadOnlyDictionary<string, JsonElement> values)
    {
        Title = title;
        Width = 640;
        Height = 520;
        MinWidth = 400;
        MinHeight = 280;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(StyleProperty, typeof(Window));
        SetResourceReference(BackgroundProperty, "Background");
        SetResourceReference(ForegroundProperty, "Text");
        var root = new DockPanel();
        Content = root;

        if (definitions.Length >= 3)
        {
            var header = Bar(SearchBox(), Dock.Top);
            root.Children.Add(header);
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    search.Focus();
                    search.SelectAll();
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape && search.IsKeyboardFocusWithin && search.Text.Length > 0)
                {
                    search.Clear();
                    e.Handled = true;
                }
            };
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var save = new Button { Content = "保存设置", IsDefault = true };
        save.Click += Save_Click;
        actions.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) });
        actions.Children.Add(save);
        root.Children.Add(Bar(actions, Dock.Bottom));
        scroll.Content = rows;
        root.Children.Add(scroll);
        foreach (var definition in definitions)
        {
            AddField(definition, values[definition.Id]);
        }
        empty.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        empty.Text = fields.Count == 0 ? "该插件未提供设置。" : "没有匹配的设置。";
        empty.Visibility = fields.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        rows.Children.Add(empty);
        Loaded += (_, _) => (definitions.Length >= 3 ? search : fields.FirstOrDefault()?.Editor ?? save).Focus();
    }

    private static Border Bar(UIElement content, Dock edge)
    {
        var border = new Border
        {
            Child = content,
            Padding = new Thickness(14, 8, 14, 8),
            BorderThickness = edge == Dock.Top ? new Thickness(0, 0, 0, 1) : new Thickness(0, 1, 0, 0)
        };
        border.SetResourceReference(Border.BackgroundProperty, "PaneSurface");
        border.SetResourceReference(Border.BorderBrushProperty, "Border");
        DockPanel.SetDock(border, edge);
        return border;
    }

    private Grid SearchBox()
    {
        var host = new Grid();
        var hint = new TextBlock
        {
            Text = "搜索设置",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 32, 0),
            IsHitTestVisible = false
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var clear = new Button
        {
            Content = new Icon { Kind = "close" },
            ToolTip = "清空搜索 (Esc)",
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        clear.SetResourceReference(StyleProperty, "ToolButton");
        clear.Click += (_, _) =>
        {
            search.Clear();
            search.Focus();
        };
        search.ToolTip = "按标题、说明或设置 ID 搜索 (Ctrl+F)";
        AutomationProperties.SetName(search, "搜索设置");
        AutomationProperties.SetName(clear, "清空搜索");
        host.Children.Add(search);
        host.Children.Add(hint);
        host.Children.Add(clear);
        search.TextChanged += (_, _) =>
        {
            var query = search.Text.Trim();
            hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            clear.Visibility = search.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            var found = false;
            foreach (var field in fields)
            {
                var d = field.Declaration;
                var match = d.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    d.Id.Contains(query, StringComparison.OrdinalIgnoreCase) || d.Description.Contains(query, StringComparison.OrdinalIgnoreCase);
                field.Row.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                found |= match;
            }
            empty.Visibility = found ? Visibility.Collapsed : Visibility.Visible;
            scroll.ScrollToTop();
        };
        return host;
    }

    private void AddField(PluginSettingDefinition definition, JsonElement value)
    {
        var body = new StackPanel();
        var row = new Border { Padding = new Thickness(16, 12, 16, 14), Child = body, BorderThickness = new Thickness(0, 0, 0, 1) };
        row.SetResourceReference(Border.BorderBrushProperty, "Border");
        var heading = new DockPanel();
        var reset = new Button { Content = "恢复默认", Padding = new Thickness(4, 2, 4, 2), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        reset.SetResourceReference(StyleProperty, "LinkButton");
        reset.SetResourceReference(FontSizeProperty, "WorkbenchDetailSize");
        AutomationProperties.SetName(reset, "恢复默认 " + definition.Title);
        DockPanel.SetDock(reset, Dock.Right);
        heading.Children.Add(reset);
        var title = new TextBlock
        {
            Text = definition.Title,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = definition.Id
        };
        heading.Children.Add(title);
        body.Children.Add(heading);
        var caption = new TextBlock
        {
            Text = definition.Type == "integer" ? definition.Id + "  ·  " + IntegerRange(definition) : definition.Id,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 6)
        };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        caption.SetResourceReference(TextBlock.FontSizeProperty, "WorkbenchDetailSize");
        body.Children.Add(caption);

        var input = new StackPanel();
        var description = new TextBlock { Text = definition.Description, TextWrapping = TextWrapping.Wrap };
        Control editor;
        if (definition.Type == "boolean")
        {
            if (string.IsNullOrWhiteSpace(description.Text))
            {
                description.Text = "启用";
            }
            editor = new CheckBox { IsChecked = value.GetBoolean(), Content = description };
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(description.Text))
            {
                description.Margin = new Thickness(0, 0, 0, 7);
                body.Children.Add(description);
            }
            var text = new TextBox { Text = value.ToString() };
            if (definition.Type == "integer")
            {
                text.HorizontalAlignment = HorizontalAlignment.Left;
                text.Width = 180;
            }
            editor = text;
        }
        AutomationProperties.SetName(editor, definition.Title);
        input.Children.Add(editor);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0), Visibility = Visibility.Collapsed };
        error.SetResourceReference(TextBlock.ForegroundProperty, "DiagnosticError");
        error.SetResourceReference(TextBlock.FontSizeProperty, "WorkbenchDetailSize");
        input.Children.Add(error);
        body.Children.Add(input);
        fields.Add(new(definition, row, editor, input, error));
        rows.Children.Add(row);

        void Changed()
        {
            reset.IsEnabled = definition.Default.ValueKind != JsonValueKind.Undefined &&
                (editor is CheckBox box ? box.IsChecked != definition.Default.GetBoolean() : ((TextBox)editor).Text != definition.Default.ToString());
            error.Visibility = Visibility.Collapsed;
            editor.ClearValue(BorderBrushProperty);
        }
        if (editor is CheckBox toggle)
        {
            toggle.Checked += (_, _) => Changed();
            toggle.Unchecked += (_, _) => Changed();
        }
        else
        {
            ((TextBox)editor).TextChanged += (_, _) => Changed();
        }
        reset.Click += (_, _) =>
        {
            if (editor is CheckBox box)
            {
                box.IsChecked = definition.Default.GetBoolean();
            }
            else
            {
                ((TextBox)editor).Text = definition.Default.ToString();
            }
            editor.Focus();
            editor.BringIntoView();
        };
        Changed();
    }

    private static string IntegerRange(PluginSettingDefinition d) => (d.Minimum, d.Maximum) switch
    {
        ({ } min, { } max) => $"{min} 至 {max} 的整数",
        ({ } min, _) => $"不小于 {min} 的整数",
        (_, { } max) => $"不大于 {max} 的整数",
        _ => "32 位整数"
    };

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (definition, row, editor, input, error) in fields)
        {
            try
            {
                var value = definition.Type switch
                {
                    "boolean" => JsonSerializer.SerializeToElement(((CheckBox)editor).IsChecked == true),
                    "integer" => JsonSerializer.SerializeToElement(int.Parse(((TextBox)editor).Text, CultureInfo.InvariantCulture)),
                    _ => JsonSerializer.SerializeToElement(((TextBox)editor).Text)
                };
                PluginContributionValidator.ValidateSetting(definition, value);
                result.Add(definition.Id, value);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or StudioXException)
            {
                // 筛选仅改变显示。恢复全部行后重新布局，才能将出错的输入框和提示一起滚入视口。
                if (row.Visibility == Visibility.Collapsed)
                {
                    search.Clear();
                }
                error.Text = definition.Type == "integer" ? $"请输入 {IntegerRange(definition)}。" : ex.Message;
                error.ToolTip = ex.Message;
                error.Visibility = Visibility.Visible;
                editor.SetResourceReference(BorderBrushProperty, "DiagnosticError");
                UpdateLayout();
                editor.Focus();
                if (editor is TextBox text)
                {
                    text.SelectAll();
                }
                input.BringIntoView(new Rect(0, 0, input.ActualWidth, Math.Min(scroll.ViewportHeight, input.ActualHeight)));
                return;
            }
        }
        Values = result;
        DialogResult = true;
    }
}
