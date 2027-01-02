namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

internal enum PluginAction
{
    Details, Toggle, Uninstall, Settings, Debug, Open, Tools, Log, CopyId
}

public partial class PluginCatalogView : UserControl
{
    private static readonly (string Token, string Title)[] Filters =
        [("@installed", "已安装"), ("@enabled", "已启用"), ("@disabled", "已停用"),
         ("@running", "运行中"), ("@builtin", "内置"), ("@error", "异常")];
    private PluginCatalogRow[] rows = [];
    private bool filtering;
    private string? selectedId;
    internal Action<PluginCatalogRow, PluginAction>? Requested
    {
        get; set;
    }

    public PluginCatalogView() => InitializeComponent();

    internal void FocusSearch()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible)
            {
                return;
            }
            CatalogFilter.Focus();
            CatalogFilter.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    internal void Present(PluginCatalogRow[] items, bool busy)
    {
        rows = items;
        ImportButton.IsEnabled = RefreshButton.IsEnabled = EmptyAction.IsEnabled = !busy;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Filter();
    }

    private static bool Matches(PluginCatalogRow row, string token) => token.ToLowerInvariant() switch
    {
        "@installed" => true,
        "@enabled" => row.Entry.Enabled,
        "@disabled" => !row.Entry.Enabled,
        "@running" => row.IsRunning,
        "@builtin" => row.Entry.IsBundled,
        "@error" => row.HasDiagnostic,
        var id when id.StartsWith("@id:", StringComparison.Ordinal) => row.Entry.Id.Equals(id[4..], StringComparison.OrdinalIgnoreCase),
        var cap when cap.StartsWith("@cap:", StringComparison.Ordinal) => row.Entry.Capabilities.Contains(cap[5..], StringComparer.OrdinalIgnoreCase),
        _ => row.DisplayName.Contains(token, StringComparison.OrdinalIgnoreCase) ||
             row.IdentityText.Contains(token, StringComparison.OrdinalIgnoreCase) ||
             row.Description.Contains(token, StringComparison.OrdinalIgnoreCase) ||
             row.CapabilityNames.Contains(token, StringComparison.OrdinalIgnoreCase) ||
             row.Entry.Capabilities.Any(cap => cap.Contains(token, StringComparison.OrdinalIgnoreCase))
    };

    private string[] Terms => CatalogFilter.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void Filter()
    {
        var terms = Terms;
        var results = rows.Where(row => terms.All(term => Matches(row, term)))
            .OrderBy(row => row.Entry.IsBundled).ThenBy(row => row.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        // 目录刷新及筛选不能切换中央文档，只有用户选择条目才显示详情。
        filtering = true;
        try
        {
            var view = new ListCollectionView(results);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(PluginCatalogRow.GroupTitle)));
            CatalogList.ItemsSource = view;
            CatalogList.SelectedItem = results.FirstOrDefault(row => row.Entry.Id == selectedId);
        }
        finally
        {
            filtering = false;
        }
        Placeholder.Visibility = CatalogFilter.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.Visibility = CatalogFilter.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        CatalogSummary.Text = terms.Length == 0 ? $"共 {rows.Length} 个" : $"{results.Count} / {rows.Length}";
        EmptyView.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyHint.Text = rows.Length == 0 ? "尚未安装插件。" : "没有匹配的插件。";
        EmptyAction.Content = rows.Length == 0 ? "从文件安装…" : "清空筛选";
    }

    private void CatalogFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (CatalogList is not null)
        {
            Filter();
        }
    }

    private void CatalogFilter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CatalogFilter.Clear();
        }
        else if (e.Key is Key.Enter or Key.Down && CatalogList.Items.Count > 0)
        {
            CatalogList.Focus();
            if (CatalogList.SelectedIndex < 0)
            {
                CatalogList.SelectedIndex = 0;
            }
            else
            {
                OpenSelected();
            }
            CatalogList.ScrollIntoView(CatalogList.SelectedItem);
            (CatalogList.ItemContainerGenerator.ContainerFromItem(CatalogList.SelectedItem) as ListBoxItem)?.Focus();
        }
        else
        {
            return;
        }
        e.Handled = true;
    }

    private void CatalogList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            FocusSearch();
        }
        else if (e.Key == Key.Enter && e.OriginalSource is ListBoxItem or ListBox)
        {
            OpenSelected();
        }
        else if ((e.Key == Key.Apps || e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift) &&
                 CatalogList.SelectedItem is PluginCatalogRow row)
        {
            ShowActions(CatalogList, row);
        }
        else
        {
            return;
        }
        e.Handled = true;
    }

    internal void OpenSelected()
    {
        if (CatalogList.SelectedItem is not PluginCatalogRow row)
        {
            return;
        }
        selectedId = row.Entry.Id;
        Requested?.Invoke(row, PluginAction.Details);
    }

    private void CatalogList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!filtering && e.OriginalSource == CatalogList)
        {
            OpenSelected();
        }
    }

    private void Row_Click(object sender, MouseButtonEventArgs e)
    {
        // WPF 再次点击同一行不会触发 SelectionChanged。齿轮只弹菜单，不抢占中央文档。
        if (sender is not FrameworkElement { DataContext: PluginCatalogRow row } || CatalogList.SelectedItem != row)
        {
            return;
        }
        for (var node = e.OriginalSource as DependencyObject; node is not null && node != sender;
             node = System.Windows.Media.VisualTreeHelper.GetParent(node))

        {
            if (node is Button)
            {
                return;
            }
        }
        OpenSelected();
    }

    private void Row_Menu(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PluginCatalogRow row } owner)
        {
            e.Handled = true;
            ShowActions(owner, row);
        }
    }

    private static ContextMenu Popup(FrameworkElement owner) => new()
    {
        PlacementTarget = owner,
        Placement = PlacementMode.Bottom
    };

    private void ShowActions(FrameworkElement owner, PluginCatalogRow row)
    {
        var menu = Popup(owner);
        void Add(string text, PluginAction action, bool enabled = true)
        {
            var item = new MenuItem { Header = text, IsEnabled = enabled };
            item.Click += (_, _) =>
            {
                if (action == PluginAction.Details)
                {
                    if (CatalogList.SelectedItem == row)
                    {
                        OpenSelected();
                    }
                    else
                    {
                        CatalogList.SelectedItem = row;
                    }
                }
                else
                {
                    Requested?.Invoke(row, action);
                }
            };
            menu.Items.Add(item);
        }
        Add("查看详情", PluginAction.Details);
        if (row.CanOpen)
        {
            Add("打开插件", PluginAction.Open);
        }
        if (row.HasSettings)
        {
            Add("插件设置…", PluginAction.Settings, row.CanSettings);
        }
        if (row.HasDebug)
        {
            Add("打开调试扩展", PluginAction.Debug, row.CanDebug);
        }
        menu.Items.Add(new Separator());
        Add(row.ToggleText, PluginAction.Toggle, row.CanToggle);
        if (!row.Entry.IsBundled)
        {
            Add("卸载…", PluginAction.Uninstall, row.CanUninstall);
        }
        menu.Items.Add(new Separator());
        Add("复制插件 ID", PluginAction.CopyId);
        menu.IsOpen = true;
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        var menu = Popup(FilterButton);
        void Add(ItemsControl parent, string title, string term, bool capability)
        {
            bool Chosen(string word) => capability ? word.StartsWith("@cap:", StringComparison.OrdinalIgnoreCase)
                : Filters.Any(item => item.Token.Equals(word, StringComparison.OrdinalIgnoreCase));
            var selected = Terms.Contains(term, StringComparer.OrdinalIgnoreCase);
            var item = new MenuItem { Header = title, IsChecked = selected, IsCheckable = true, InputGestureText = capability ? "" : term };
            item.Click += (_, _) =>
            {
                var keep = Terms.Where(word => !Chosen(word));
                CatalogFilter.Text = string.Join(' ', selected ? keep : keep.Prepend(term));
                CatalogFilter.CaretIndex = CatalogFilter.Text.Length;
                CatalogFilter.Focus();
            };
            parent.Items.Add(item);
        }
        foreach (var (token, title) in Filters)
        {
            Add(menu, title, token, false);
        }
        var capabilities = new MenuItem { Header = "按能力筛选" };
        foreach (var name in rows.SelectMany(row => row.Entry.Capabilities).Distinct().OrderBy(PluginCatalogRow.CapabilityName))

        {
            Add(capabilities, PluginCatalogRow.CapabilityName(name), "@cap:" + name, true);
        }
        if (capabilities.Items.Count > 0)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(capabilities);
        }
        menu.IsOpen = true;
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = Popup(MoreButton);
        void Link(string title, Button button)
        {
            var item = new MenuItem { Header = title, IsEnabled = button.IsEnabled };
            item.Click += (_, _) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            menu.Items.Add(item);
        }
        Link("从 .studioxplugin 文件安装…", ImportButton);
        Link("刷新插件", RefreshButton);
        Link("插件工具", ToolsButton);
        menu.IsOpen = true;
    }

    private void Empty_Click(object sender, RoutedEventArgs e)
    {
        if (rows.Length == 0)
        {
            ImportButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        else
        {
            Clear_Click(sender, e);
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        CatalogFilter.Clear();
        CatalogFilter.Focus();
    }
}
