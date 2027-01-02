namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

/// <summary>可取消的统一检索窗口；关闭后不再接收迟到结果。</summary>
internal sealed class QuickPickWindow : Window
{
    internal TextBox Query { get; } = new() { Margin = new(12, 12, 12, 8), MinHeight = 36, VerticalContentAlignment = VerticalAlignment.Center };
    internal ListBox Results { get; } = new();
    private readonly TextBlock status = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly Control shortcuts = new() { Focusable = false, Visibility = Visibility.Collapsed };
    private CancellationTokenSource? cancellation;
    private bool finished;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<QuickPickItem>>> search;
    public QuickPickItem? Selected => Results.SelectedItem as QuickPickItem;
    public QuickPickWindow(string title, Func<string, CancellationToken, Task<IReadOnlyList<QuickPickItem>>> search)
    {
        this.search = search;
        Title = title;
        Width = 820;
        Height = 470;
        MinWidth = 550;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(StyleProperty, typeof(Window));
        SetResourceReference(BackgroundProperty, "Surface");
        SetResourceReference(ForegroundProperty, "Text");
        Query.SetResourceReference(BackgroundProperty, "EditorSurface");
        Query.SetResourceReference(TemplateProperty, "QuickPickQuery");
        Results.SetResourceReference(StyleProperty, "QuickPickResults");
        status.SetResourceReference(TextBlock.FontSizeProperty, "WorkbenchDetailSize");
        shortcuts.SetResourceReference(TemplateProperty, "QuickPickShortcuts");
        System.Windows.Automation.AutomationProperties.SetName(Query, title + " 搜索");
        System.Windows.Automation.AutomationProperties.SetName(Results, title + " 结果");
        var footer = new DockPanel { Margin = new(16, 8, 16, 10) };
        DockPanel.SetDock(shortcuts, Dock.Right);
        footer.Children.Add(shortcuts);
        footer.Children.Add(status);
        var grid = new Grid();
        grid.RowDefinitions.Add(new()
        {
            Height = GridLength.Auto
        });
        grid.RowDefinitions.Add(new());
        grid.RowDefinitions.Add(new()
        {
            Height = GridLength.Auto
        });
        Grid.SetRow(Results, 1);
        Grid.SetRow(footer, 2);
        grid.Children.Add(Query);
        grid.Children.Add(Results);
        grid.Children.Add(footer);
        Content = grid;
        Query.TextChanged += async (_, _) => await RefreshAsync();
        Results.MouseDoubleClick += (_, e) =>
        {
            // 首项默认选中。双击列表留白或滚动条不能执行该命令。
            if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(Results, source) is ListBoxItem { IsSelected: true })
            {
                e.Handled = true;
                Accept();
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                Accept();
                e.Handled = true;
            }
            else if (Query.IsKeyboardFocusWithin && e.Key is Key.Down or Key.Up)
            {
                if (Results.Items.Count > 0)
                {
                    Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, Results.Items.Count - 1);
                    Results.ScrollIntoView(Results.SelectedItem);
                }
                e.Handled = true;
            }
        };
        Loaded += async (_, _) =>
        {
            Query.Focus();
            await RefreshAsync();
        };
        Closed += (_, _) =>
        {
            finished = true;
            cancellation?.Cancel();
        };
    }
    private void Accept()
    {
        if (Selected is not null)
        {
            DialogResult = true;
        }
    }
    internal Task RefreshResultsAsync() => RefreshAsync();
    private async Task RefreshAsync()
    {
        cancellation?.Cancel();
        var current = new CancellationTokenSource();
        cancellation = current;
        try
        {
            status.ToolTip = null;
            status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            status.Text = "正在查找…";
            shortcuts.Visibility = Visibility.Collapsed;
            Results.ItemsSource = null;
            await Task.Delay(120, current.Token);
            var items = await search(Query.Text, current.Token);
            if (finished || current.IsCancellationRequested)
            {
                return;
            }
            Results.ItemsSource = items;
            Results.SelectedIndex = items.Count > 0 ? 0 : -1;
            if (items.Count > 0)
            {
                Results.ScrollIntoView(items[0]);
            }
            status.Text = items.Count == 0 ? "没有匹配项" : $"{items.Count} 项";
            shortcuts.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!finished && !current.IsCancellationRequested)
            {
                status.SetResourceReference(TextBlock.ForegroundProperty, "DiagnosticError");
                status.Text = ex.Message;
                status.ToolTip = new TextBlock { Text = ex.ToString(), TextWrapping = TextWrapping.Wrap, MaxWidth = 640 };
            }
        }
        finally
        {
            if (cancellation == current)
            {
                cancellation = null;
            }
            current.Dispose();
        }
    }
}
