namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Application.Plugins;

public partial class PluginDetailView : UserControl
{
    internal PluginCatalogRow? Selected => Product.DataContext as PluginCatalogRow;
    internal Action<PluginCatalogRow, PluginAction>? Requested
    {
        get; set;
    }
    internal string? PluginId
    {
        get; private set;
    }

    public PluginDetailView() => InitializeComponent();

    private void Body_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 42 * FontSize;
        Glyph.Visibility = e.NewSize.Width < 21 * FontSize ? Visibility.Collapsed : Visibility.Visible;
        Permission.Margin = new Thickness(Glyph.Visibility == Visibility.Visible ? 122 : 0, 0, 0, 10);
        InfoColumn.Width = narrow ? new GridLength(0) : new GridLength(2, GridUnitType.Star);
        Grid.SetColumn(Info, narrow ? 0 : 1);
        Grid.SetRow(Info, narrow ? 1 : 0);
        Info.BorderThickness = narrow ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
        Info.Padding = narrow ? new Thickness(0, 18, 0, 0) : new Thickness(24, 0, 0, 0);
        About.Margin = narrow ? new Thickness(0, 0, 0, 18) : new Thickness(0, 0, 24, 0);
    }

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row && sender is Button { Tag: string name } && Enum.TryParse<PluginAction>(name, out var action))

        {
            Requested?.Invoke(row, action);
        }
    }

    internal void Present(PluginCatalogRow? row, PluginActiveContribution? active, IEnumerable<Button> commands)
    {
        CommandList.Children.Clear();
        Product.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        Missing.Visibility = row is null ? Visibility.Visible : Visibility.Collapsed;
        Product.DataContext = row;
        if (row is null)
        {
            return;
        }
        if (PluginId != row.Entry.Id)
        {
            PluginId = row.Entry.Id;
            Pages.SelectedIndex = 0;
            Scroll.ScrollToTop();
        }
        Toggle.SetResourceReference(StyleProperty, row.Entry.Enabled ? typeof(Button) : "PrimaryButton");
        Runtime.Text = Availability.Text = row.HasDiagnostic ? "插件清单或兼容性检查未通过。请查看诊断。" :
            row.IsRunning ? "插件已在当前会话运行。" :
            !row.Entry.Enabled ? "插件已停用，启用后才会加载。" :
            row.Entry.Manifest?.Scope == "project" ? "已授权，当前未运行。打开匹配的工程后加载。" :
            "已授权，当前未运行。请查看插件日志。";
        // 复用已注册的命令对象，保留宿主生命周期、实际可用性及快捷键冲突检查。
        if (row.IsRunning)
        {
            foreach (var source in commands.Where(button => Equals(button.Tag, row.Entry.Id)))
            {
                var line = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
                if (source.ToolTip is string shortcut)
                {
                    var keys = new TextBlock { Text = shortcut, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
                    keys.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                    DockPanel.SetDock(keys, Dock.Right);
                    line.Children.Add(keys);
                }
                var text = (string)source.Content;
                var prefix = row.DisplayName + " · ";
                var label = new TextBlock { Text = text.StartsWith(prefix, StringComparison.Ordinal) ? text[prefix.Length..] : text, TextWrapping = TextWrapping.Wrap };
                var button = new Button { Command = source.Command, Content = label, HorizontalContentAlignment = HorizontalAlignment.Left };
                button.SetResourceReference(StyleProperty, "LinkButton");
                line.Children.Add(button);
                CommandList.Children.Add(line);
            }
        }
        if (CommandList.Children.Count == 0)

        {
            CommandList.Children.Add(new TextBlock { Text = "当前没有可用的插件命令。", TextWrapping = TextWrapping.Wrap });
        }
        Contributions.Text = row.IsRunning && active is { Contribution: var c }
            ? $"面板 {c.Panels.Length}    设置 {c.Settings.Length}    调试扩展 {c.DebugAdapters.Length}    Agent 工具 {c.AgentTools.Length}"
            : row.CapabilityText;
    }
}
