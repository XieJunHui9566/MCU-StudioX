namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Application;

public sealed class BuildHistoryView : UserControl
{
    private readonly ComboBox baseline = new() { DisplayMemberPath = "DisplayName" };
    private readonly ComboBox current = new() { DisplayMemberPath = "DisplayName" };
    private readonly WrapPanel buttons = new();
    private readonly List<Button> pairActions = [];
    private readonly DataGrid changes = new() { IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, MinRowHeight = 30 };
    private readonly TextBlock description = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 2, 0, 8) };
    public Func<string, Task>? Requested
    {
        get; set;
    }
    public BuildHistorySummary? Before => baseline.SelectedItem as BuildHistorySummary;
    public BuildHistorySummary? After => current.SelectedItem as BuildHistorySummary;
    internal int ComparisonCount => changes.Items.Count;
    internal string DescriptionText => description.Text;
    public BuildHistoryView()
    {
        changes.SetResourceReference(StyleProperty, "DebugGrid");
        VirtualizingPanel.SetIsVirtualizing(changes, true);
        VirtualizingPanel.SetVirtualizationMode(changes, VirtualizationMode.Recycling);
        foreach (var (header, property, width) in new[]
        {
            ("类别", nameof(BuildComparisonRow.Category), 120d), ("名称", nameof(BuildComparisonRow.Name), -1d),
            ("基准", nameof(BuildComparisonRow.Before), 85d), ("当前", nameof(BuildComparisonRow.After), 85d),
            ("变化", nameof(BuildComparisonRow.Difference), 85d)
        })
        {
            var binding = new System.Windows.Data.Binding(property);
            if (property == nameof(BuildComparisonRow.Difference))
            {
                binding.StringFormat = "{0:+0;-0;0}";
            }
            // 大字号下各数值可能正好占满列宽，留出间距以免相邻数据读成一串。
            var text = new Style(typeof(TextBlock), DataGridTextColumn.DefaultElementStyle);
            text.Setters.Add(new Setter(MarginProperty, new Thickness(7, 2, 7, 2)));
            text.Setters.Add(new Setter(VerticalAlignmentProperty, VerticalAlignment.Center));
            if (property == nameof(BuildComparisonRow.Name))
            {
                text.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
                text.Setters.Add(new Setter(ToolTipProperty, new System.Windows.Data.Binding(property)));
            }
            changes.Columns.Add(new DataGridTextColumn
            {
                Header = header,
                Binding = binding,
                ElementStyle = text,
                MinWidth = width < 0 ? 150 : width,
                Width = width < 0 ? new DataGridLength(1, DataGridLengthUnitType.Star) : DataGridLength.SizeToCells
            });
        }
        var body = new DockPanel { Margin = new(12, 8, 12, 8) };
        var top = new StackPanel();
        description.SetResourceReference(FontSizeProperty, "WorkbenchDetailSize");
        description.SetResourceReference(ForegroundProperty, "Muted");
        var picks = new WrapPanel();
        foreach (var (label, picker) in new[] { ("基准", baseline), ("比较", current) })
        {
            var group = new DockPanel { Margin = new(0, 0, 8, 8), MaxWidth = 460 };
            group.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) });
            System.Windows.Automation.AutomationProperties.SetName(picker, label + "快照");
            picker.SelectionChanged += (_, _) => SelectionChanged();
            group.Children.Add(picker);
            picks.Children.Add(group);
        }
        picks.SizeChanged += (_, _) => picks.ItemWidth = Math.Min(468, Math.Floor(picks.ActualWidth / (picks.ActualWidth < 480 ? 1 : 2)));
        top.Children.Add(picks);
        foreach (var (title, action, hint) in new[]
        {
            ("比较", "compare", "比较两次成功构建。MAP 显示静态占用，Ninja 各步骤可能来自增量构建，不能相加当作总耗时。"),
            ("导出对比", "export", "导出两次快照和全部对比数据为 JSON。"),
            ("保存快照", "capture", "保存当前构建快照，每个工程最多保留最近 20 次。"),
            ("刷新历史", "refresh", "重新读取本工程最近 20 次成功构建。")
        })
        {
            var button = new Button { Content = title, ToolTip = hint, Margin = new(0, 0, 8, 4), Padding = new(10, 5, 10, 5) };
            ToolTipService.SetShowOnDisabled(button, true);
            if (action is "compare" or "export")
            {
                pairActions.Add(button);
            }
            if (action == "compare")
            {
                button.SetResourceReference(StyleProperty, "PrimaryButton");
            }
            button.Click += async (_, _) =>
            {
                if (Requested is { } run)
                {
                    await run(action);
                }
            };
            buttons.Children.Add(button);
        }
        top.Children.Add(buttons);
        top.Children.Add(description);
        var controls = new ScrollViewer { Content = top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        body.SizeChanged += (_, _) => controls.MaxHeight = Math.Max(body.ActualHeight * .5, body.ActualHeight - 82);
        DockPanel.SetDock(controls, Dock.Top);
        body.Children.Add(controls);
        body.Children.Add(changes);
        Content = body;
        SelectionChanged();
    }
    public void SetBusy(bool busy)
    {
        buttons.IsEnabled = baseline.IsEnabled = current.IsEnabled = !busy;
    }

    public void SetSnapshots(IReadOnlyList<BuildHistorySummary> snapshots)
    {
        baseline.ItemsSource = current.ItemsSource = snapshots;
        baseline.SelectedIndex = snapshots.Count == 0 ? -1 : Math.Max(0, snapshots.Count - 2);
        current.SelectedIndex = snapshots.Count - 1;
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        changes.ItemsSource = null;
        baseline.ToolTip = Before?.DisplayName;
        current.ToolTip = After?.DisplayName;
        var distinct = Before != null && After != null && Before.Id != After.Id;
        foreach (var button in pairActions)
        {
            button.IsEnabled = distinct;
        }
        description.Text = baseline.Items.Count < 2 ? "需要两次成功构建快照才能比较，已有构建可手动保存。" :
            distinct ? $"已保存 {baseline.Items.Count} / 20 次构建，可比较所选快照。" : "请选择两次不同的构建。";
    }

    public async Task CompareAsync(BuildHistorySnapshot before, BuildHistorySnapshot after, CancellationToken token)
    {
        var rows = await Task.Run(() => BuildHistoryService.Compare(before, after, token), token);
        token.ThrowIfCancellationRequested();
        if (Before?.Id != before.Id || After?.Id != after.Id)
        {
            return;
        }
        changes.ItemsSource = rows;
        description.Text = $"构建用时（不含健康检查和分析）{before.BuildSeconds?.ToString("F2") ?? "未记录"} → {after.BuildSeconds?.ToString("F2") ?? "未记录"} 秒，开发环境组件版本 {before.Details.Project.ToolsetVersion} → {after.Details.Project.ToolsetVersion}。构建配置变化也会影响结果。";
    }
}
