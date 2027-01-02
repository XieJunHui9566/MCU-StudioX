namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using StudioX.Extensions.Abstractions;

internal sealed partial class PluginMcuConfigurationView
{
    private double packageZoom = 0.7;
    private Vector packagePan;
    private PluginMcuPackageDiagram? packageDiagram;
    private ContextMenu? pinMenu;
    private Action? dismissPinMenu;
    private bool requestedPinContext;
    private string? requestedMenuPin;
    private PluginMcuConfigurationState? selectionBaseline;

    private FrameworkElement Pins()
    {
        var body = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        body.Children.Add(Text(State.PackageName + " · 顶视封装示意", true));
        var legend = new WrapPanel { Margin = new Thickness(0, 4, 0, 8) };
        AddLegend(legend, "未分配", "#9AA2AD");
        AddLegend(legend, "已分配", "#58B67D");
        AddLegend(legend, "电源", "#CB8993");
        AddLegend(legend, "地", "#798492");
        AddLegend(legend, "保留", "#AF9AC4");
        var selectedLegend = new Border { Width = 8, Height = 8, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        selectedLegend.SetResourceReference(BackgroundProperty, "Accent");
        legend.Children.Add(selectedLegend);
        legend.Children.Add(Text("选中外框"));
        body.Children.Add(legend);

        var workspace = new Grid();
        var sidebar = new ColumnDefinition();
        workspace.ColumnDefinitions.Add(sidebar);
        workspace.ColumnDefinitions.Add(new ColumnDefinition());
        workspace.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        workspace.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var drawing = new StackPanel();
        packageDiagram = new PluginMcuPackageDiagram(State, async pin => await SelectPackagePinAsync(pin), pin => SelectPackagePinAsync(pin, context: true));
        var viewport = new PluginMcuDiagramViewport(packageDiagram, packageZoom, packagePan);
        drawing.Children.Add(ZoomBar(viewport, "封装图缩放", 0.35, () =>
        {
            packageZoom = viewport.Zoom;
            packagePan = viewport.Pan;
        }));
        viewport.SizeChanged += (_, _) =>
        {
            if (packagePan == default && packageZoom <= 0.7 && viewport.ActualWidth > 20 &&
                packageDiagram.Width * packageZoom > viewport.ActualWidth)

            {
                viewport.ResetView();
            }
        };
        drawing.Children.Add(viewport);
        drawing.Children.Add(Text("左键分配功能 · 右键命名和锁定 · 拖动平移 · 滚轮缩放"));
        var settings = new StackPanel();
        AddFieldGroups(settings, "peripherals");
        var parameters = new ScrollViewer { Content = settings, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        parameters.PreviewMouseWheel += (_, e) =>
        {
            // 参数已完整展开或到达边界时让外层文档继续滚动，避免鼠标停在参数区后无法返回工具栏。
            if (e.Delta > 0 ? parameters.VerticalOffset > 0 : parameters.VerticalOffset < parameters.ScrollableHeight)
            {
                return;
            }
            e.Handled = true;
            workspace.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = Mouse.MouseWheelEvent });
        };
        workspace.Children.Add(parameters);
        workspace.Children.Add(drawing);
        // 按插件正文可用宽度分栏。窄屏下让图形和参数各自占满整行，复用原控件和未提交输入。
        void FitWorkspace()
        {
            var width = workspace.ActualWidth;
            var column = Math.Max(290, 16 * parameters.FontSize);
            var compact = width < column + 440;
            sidebar.Width = new GridLength(compact ? 0 : column);
            Grid.SetColumn(drawing, 1);
            Grid.SetColumn(parameters, compact ? 1 : 0);
            Grid.SetRow(parameters, compact ? 1 : 0);
            parameters.MaxHeight = compact ? double.PositiveInfinity : 560;
            parameters.Margin = compact ? new Thickness(0, 8, 0, 0) : new Thickness(0, 0, 14, 0);
            viewport.Height = compact ? Math.Clamp(width, 270, 500) : 500;
        }
        FitWorkspace();
        workspace.SizeChanged += (_, _) => FitWorkspace();
        body.Children.Add(workspace);
        return body;
    }

    private async Task SelectPackagePinAsync(PluginMcuPin pin, bool context = false)
    {
        if (HasUnappliedFields())
        {
            await Send(new
            {
                action = "parameters",
                values = fields.ToDictionary(item => item.Key, item => item.Value(), StringComparer.Ordinal)
            });
            if (HasUnappliedFields())
            {
                return;
            }
        }
        ClosePinMenu();
        requestedMenuPin = pin.Id;
        requestedPinContext = context;
        selectionBaseline = State;
        await Send(new
        {
            action = "selectPin",
            pinId = pin.Id
        });
        QueuePinMenu();
    }

    private void QueuePinMenu()
    {
        // 面板事件可能晚于命令响应到达；收到选择快照后，再绑定到新的引脚控件。
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (IsLoaded && IsEnabled && Page == 0 && requestedMenuPin is { } id && State.SelectedPinId == id &&
                !ReferenceEquals(State, selectionBaseline) && packageDiagram is not null && pinMenu?.IsOpen != true)
            {
                OpenPinMenu(State.Pins.Single(item => item.Id == id));
            }
        }));
    }

    private void ClosePinMenu(bool retainRequest = false)
    {
        var dismiss = dismissPinMenu;
        pinMenu = null;
        dismissPinMenu = null;
        if (!retainRequest)
        {
            requestedMenuPin = null;
            selectionBaseline = null;
        }
        dismiss?.Invoke();
    }

    private void OpenPinMenu(PluginMcuPin pin)
    {
        ClosePinMenu(retainRequest: true);
        if (packageDiagram is null)
        {
            return;
        }
        var snapshot = State;
        var anchor = packageDiagram.PinAnchor(pin.Id);
        async Task SubmitAsync(object arguments)
        {
            // 面板刷新或工程切换后，旧菜单不再代表当前插件快照。
            if (IsLoaded && IsEnabled && ReferenceEquals(State, snapshot) && Page == 0)
            {
                requestedMenuPin = null;
                await Send(arguments);
            }
        }
        if (requestedPinContext)
        {
            var context = new PluginMcuPinContextMenu(anchor, pin, SubmitAsync);
            pinMenu = context;
            dismissPinMenu = context.Dismiss;
        }
        else
        {
            var functions = new PluginMcuPinFunctionMenu(anchor, pin, function => SubmitAsync(new { action = "assignPin", pinId = pin.Id, functionId = function }));
            pinMenu = functions;
            dismissPinMenu = functions.Dismiss;
        }
        anchor.ContextMenu = pinMenu;
        var menu = pinMenu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(pinMenu, menu))
            {
                requestedMenuPin = null;
            }
        };
        pinMenu.IsOpen = true;
    }

    private static void AddLegend(Panel panel, string label, string color)
    {
        var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 0) };
        item.Children.Add(new Border { Width = 8, Height = 8, Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)), CornerRadius = new CornerRadius(1), Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
        item.Children.Add(Text(label));
        panel.Children.Add(item);
    }
}
