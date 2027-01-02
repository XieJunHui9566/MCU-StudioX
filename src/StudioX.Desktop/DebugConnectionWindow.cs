namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using StudioX.Application;

/// <summary>明确选择连接模式并展示应用服务阶段；窗口不拥有设备。</summary>
public sealed class DebugConnectionWindow : Window
{
    private readonly DebugLaunchService service;
    private readonly Func<bool, bool, CancellationToken, Task> connect;
    private readonly bool allowReset;
    private CancellationTokenSource? cancellation;
    private readonly CheckBox reset = new() { Content = "复位连接（需接好 NRST，会复位并暂停）", Margin = new(0, 4, 16, 4) };
    private readonly CheckBox legacy = new()
    {
        Content = "旧版 ST-Link 兼容模式（HLA）",
        Margin = new(0, 4, 0, 4),
        ToolTip = "仅当探针固件不支持默认接口时使用。只影响本次调试，不切换探针或更改下载设置。"
    };
    private readonly Button start = new() { Content = "开始连接", IsDefault = true, Padding = new(12, 6, 12, 6) };
    private readonly Button cancel = new() { Content = "关闭", Margin = new(8, 0, 0, 0), Padding = new(12, 6, 12, 6) };
    private readonly DataGrid grid = new() { IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, MinRowHeight = 30 };
    private readonly TextBox detail = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock elapsed = new() { Margin = new(0, 8, 0, 8), TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool working;
    private bool showReport;
    private DebugLaunchReport? rendered;
    private string? localError;

    public DebugConnectionWindow(DebugLaunchService service, string target, bool allowReset,
        Func<bool, bool, CancellationToken, Task> connect, bool review = false, bool allowStLinkHla = false)
    {
        this.service = service;
        this.connect = connect;
        this.allowReset = allowReset && !review;
        showReport = review;
        Title = "调试连接与恢复";
        Width = 880;
        Height = 620;
        MinWidth = 620;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(StyleProperty, typeof(Window));
        SetResourceReference(BackgroundProperty, "ChromeSurface");
        SetResourceReference(ForegroundProperty, "Text");
        grid.SetResourceReference(StyleProperty, "DebugGrid");
        var cell = new Style(typeof(TextBlock), DataGridTextColumn.DefaultElementStyle);
        cell.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        cell.Setters.Add(new Setter(MarginProperty, new Thickness(6, 3, 6, 3)));
        cell.Setters.Add(new Setter(VerticalAlignmentProperty, VerticalAlignment.Center));
        foreach (var (label, field, width) in new[]
        {
            ("阶段", nameof(DebugLaunchStep.Name), DataGridLength.Auto),
            ("状态", nameof(DebugLaunchStep.Status), DataGridLength.Auto),
            ("说明", nameof(DebugLaunchStep.Detail), new DataGridLength(1, DataGridLengthUnitType.Star))
        })
        {
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = label,
                Binding = new System.Windows.Data.Binding(field),
                ElementStyle = cell,
                Width = width
            });
        }
        start.SetResourceReference(StyleProperty, "PrimaryButton");
        var body = new Grid { Margin = new(16) };
        body.RowDefinitions.Add(new()
        {
            Height = GridLength.Auto
        });
        body.RowDefinitions.Add(new()
        {
            Height = new(3.5, GridUnitType.Star)
        });
        body.RowDefinitions.Add(new()
        {
            Height = new(2, GridUnitType.Star)
        });
        body.RowDefinitions.Add(new()
        {
            Height = GridLength.Auto
        });
        var top = new StackPanel();
        var heading = new TextBlock { Text = target, TextWrapping = TextWrapping.Wrap };
        heading.SetResourceReference(TextBlock.FontSizeProperty, "WorkbenchHeadingSize");
        top.Children.Add(heading);
        top.Children.Add(new TextBlock { Text = "连接后暂停目标，使用板上现有固件。", TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) });
        reset.Visibility = this.allowReset ? Visibility.Visible : Visibility.Collapsed;
        legacy.Visibility = allowStLinkHla && !review ? Visibility.Visible : Visibility.Collapsed;
        start.IsEnabled = !review;
        top.Children.Add(new WrapPanel { Children = { reset, legacy }, Margin = new(0, 4, 0, 0) });
        top.Children.Add(elapsed);
        var options = new ScrollViewer { Content = top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        body.Children.Add(options);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 10, 0, 0) };
        buttons.Children.Add(start);
        buttons.Children.Add(cancel);
        Grid.SetRow(buttons, 3);
        body.Children.Add(buttons);
        // 探针和器件名称可能很长，保留阶段记录、诊断以及取消操作的位置。
        body.SizeChanged += (_, _) => options.MaxHeight = Math.Max(110, body.ActualHeight - buttons.ActualHeight - 170);
        Grid.SetRow(detail, 2);
        body.Children.Add(detail);
        Grid.SetRow(grid, 1);
        body.Children.Add(grid);
        Content = body;
        start.Click += async (_, _) => await ConnectAsync();
        cancel.Click += (_, _) =>
        {
            if (working)
            {
                cancellation?.Cancel();
                cancel.IsEnabled = false;
            }
            else
            {
                Close();
            }
        };
        service.Changed += OnChanged;
        timer.Tick += (_, _) => Update();
        timer.Start();
        Closing += (_, e) =>
        {
            if (working)
            {
                e.Cancel = true;
                cancellation?.Cancel();
            }
        };
        Closed += (_, _) =>
        {
            service.Changed -= OnChanged;
            timer.Stop();
        };
        Update();
    }

    private void OnChanged() => Dispatcher.BeginInvoke(Update);
    private void Update()
    {
        if (!showReport)
        {
            if (grid.ItemsSource is not null)
            {
                return;
            }
            grid.ItemsSource = DebugLaunchService.CreateSteps();
            elapsed.Text = "请确认探针和目标供电，准备好后点击「开始连接」。";
            detail.Text = "请先使用普通连接。调试不会自动下载固件。" +
                (legacy.Visibility == Visibility.Visible ? "\n若提示探针固件仅支持 HLA，请勾选旧版 ST-Link 兼容模式后重新连接。" : "") +
                (allowReset ? "\n若板上程序关闭了 SWD，请接好 NRST 后再选择复位连接。" : "");
            return;
        }
        var report = service.Current;
        if (!ReferenceEquals(rendered, report))
        {
            grid.ItemsSource = report.Steps;
            rendered = report;
        }
        var diagnostic = localError ?? report.Diagnostic;
        elapsed.Text = report.Busy ? $"已等待 {(DateTimeOffset.UtcNow - report.StartedAtUtc).TotalSeconds:0} 秒 · 时间来自宿主" :
            diagnostic is not null && start.IsEnabled ? "未建立连接。请按下方提示检查后重新连接。" : "连接记录已保留，可查看各阶段结果。";
        detail.Text = (report.LogPath is null ? "" : "原始日志：" + report.LogPath + "\n") + diagnostic;
    }

    private async Task ConnectAsync()
    {
        if (working || !start.IsEnabled)
        {
            return;
        }
        // 失败或取消后允许用户在同一窗口调整连接方式。每次都重新核对工程和 ELF，不自动复位或重连。
        using var attempt = new CancellationTokenSource();
        cancellation = attempt;
        localError = null;
        showReport = true;
        working = true;
        start.IsEnabled = reset.IsEnabled = legacy.IsEnabled = false;
        cancel.Content = "取消连接";
        try
        {
            await connect(allowReset && reset.IsChecked == true, legacy.IsChecked == true, attempt.Token);
        }
        catch (Exception error)
        {
            localError = error.ToString();
            start.Content = "重新连接";
            start.IsEnabled = true;
            reset.IsEnabled = allowReset;
            legacy.IsEnabled = true;
        }
        finally
        {
            working = false;
            cancellation = null;
            cancel.Content = "关闭";
            cancel.IsEnabled = true;
            Update();
        }
    }
}
