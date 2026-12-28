namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Engine.Hdl;

/// <summary>管理电路图导航和选择；综合、输入校验及导出由应用服务处理。</summary>
public partial class HdlSchematicView : UserControl
{
    private HdlSchematicService? service;
    private sealed record ViewState(HdlDiagram Diagram, object? Selection, TraceEndpoint? Endpoint,
        double Zoom, double HorizontalOffset, double VerticalOffset);

    private readonly Stack<ViewState> history = new();
    private readonly Dictionary<string, HdlDiagram> diagrams = new(StringComparer.Ordinal);
    private bool changingModule;
    private int viewportRequest;
    private double zoom = 1;
    private bool stale;
    public HdlSchematicResult? Result
    {
        get; private set;
    }
    public event EventHandler? GenerateRequested;
    public event EventHandler? UseDesignRequested;
    public event EventHandler? EditRequested;
    public event EventHandler? ExportRequested;
    public event EventHandler? LogRequested;
    public event Action<string>? SourceRequested;

    public HdlSchematicView()
    {
        InitializeComponent();
        Surface.SelectionChanged += SelectionChanged;
        Viewport.ScrollChanged += (_, _) => UpdateViewport();
        Surface.NodeActivated += ActivateNode;
        foreach (var box in new[] { Sources, Includes, Defines, TopModule })
        {
            box.TextChanged += (_, _) =>
            {
                if (Result is not null)
                {
                    MarkStale();
                }
            };
        }
        PreserveLogic.Click += (_, _) =>
        {
            if (Result is not null)
            {
                MarkStale();
            }
        };
        Flatten.Click += (_, _) =>
        {
            if (Result is not null)
            {
                MarkStale();
            }
        };
    }

    public void Configure(HdlSchematicService value, HdlSchematicSettings settings)
    {
        service = value;
        Flatten.IsChecked = settings.Flatten;
        PreserveLogic.IsChecked = settings.PreserveLogic;
        LoadDesign(settings);
    }

    public void LoadDesign(HdlSchematicSettings settings)
    {
        Sources.Text = string.Join("\n", settings.Sources);
        Includes.Text = string.Join("\n", settings.IncludeDirectories);
        Defines.Text = string.Join(" ", settings.Defines);
        TopModule.Text = settings.TopModule;
    }

    public HdlSchematicSettings ReadSettings() => new(1, Lines(Sources.Text), Lines(Includes.Text),
        Defines.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), TopModule.Text.Trim(), Flatten.IsChecked == true)
    {
        PreserveLogic = PreserveLogic.IsChecked == true
    };

    public void Clear(string message = "点击“生成电路图”查看当前 Verilog 的逻辑结构。")
    {
        Result = null;
        stale = false;
        history.Clear();
        diagrams.Clear();
        viewportRequest++;
        Modules.ItemsSource = null;
        Surface.SetDiagram(null);
        SetSignalCatalog(null);
        Summary.Text = message;
        ExportButton.IsEnabled = LogButton.IsEnabled = BackButton.IsEnabled = false;
    }

    public void SetBusy(bool busy)
    {
        GenerateButton.IsEnabled = SettingsPanel.IsEnabled = !busy;
    }

    private void UseDesign_Click(object sender, RoutedEventArgs e) => UseDesignRequested?.Invoke(this, EventArgs.Empty);

    public void ReportAttempt(string message)
    {
        if (Result is not null)
        {
            stale = true;
            UpdateSourceButton();
            message += " 当前显示上次综合快照，日志与导出对应旧图。";
        }
        Summary.Text = message;
    }

    public void ShowResult(HdlSchematicResult result, HdlDiagram[] prepared)
    {
        Result = result;
        stale = false;
        history.Clear();
        diagrams.Clear();
        foreach (var diagram in prepared)
        {
            diagrams.Add(diagram.ModuleName, diagram);
        }
        changingModule = true;
        Modules.ItemsSource = result.Modules.Select(module => module.Name).ToArray();
        changingModule = false;
        SetSignalCatalog(result);
        ShowModule(result.TopModule);
        ExportButton.IsEnabled = LogButton.IsEnabled = true;
    }

    public void MarkStale()
    {
        stale = true;
        var local = Surface.Diagram is { } diagram && diagrams.GetValueOrDefault(diagram.ModuleName) != diagram;
        Summary.Text = local ? "上次综合快照 · 局部视图 · 源码或配置已改变，请重新生成。" :
            "源码或配置已改变，下图属于上次综合快照；请重新生成。";
        UpdateSourceButton();
    }

    private void ShowModule(string name, HdlDiagram? view = null)
    {
        if (Result?.Modules.FirstOrDefault(item => item.Name == name) is not { } module || service is null)
        {
            return;
        }
        changingModule = true;
        Modules.SelectedItem = name;
        changingModule = false;
        if (!diagrams.TryGetValue(name, out var diagram))
        {
            diagrams.Add(name, diagram = service.CreateDiagram(module));
        }
        Surface.SetDiagram(view ?? diagram);
        var mode = Result.Settings.PreserveLogic ? "优化前 RTL" : "优化后 RTL";
        Summary.Text = $"{name} · {module.Cells.Length} 个元件 · {module.Ports.Length} 个端口 · {mode}（未做布局布线或时序分析）";
        if (view is not null && !ReferenceEquals(view, diagram))

        {
            Summary.Text = $"{name} · 局部视图 · {view.Nodes.Length} 个节点 · 仅显示局部连接，返回可查看全图 · {mode}";
        }
        if (module.IsBlackBox)
        {
            Summary.Text += " · 黑盒模块，仅有端口声明";
        }
        if (Result.Warnings.Length > 0)
        {
            Summary.Text += $" · {Result.Warnings.Length} 条警告，请查看综合日志";
        }
        if (stale)
        {
            MarkStale();
        }
        BackButton.IsEnabled = history.Count > 0;
        Fit();
        ScheduleViewport(Fit);
    }

    private void NavigateModule(string name)
    {
        if (Surface.Diagram is { } diagram)
        {
            if (diagram.ModuleName == name && ReferenceEquals(diagram, diagrams[name]))
            {
                return;
            }
            history.Push(new(diagram, Surface.Selection, TraceEndpoints.SelectedItem as TraceEndpoint,
                zoom, Viewport.HorizontalOffset, Viewport.VerticalOffset));
        }
        ShowModule(name);
    }

    private HdlDiagramNode? FocusCell()
    {
        var selected = Surface.Selection as HdlDiagramNode ?? (TraceEndpoints.SelectedItem as TraceEndpoint)?.Node;
        if (selected?.Id.StartsWith("cell:", StringComparison.Ordinal) == true)
        {
            return selected;
        }
        return (Surface.Selection as SignalTrace)?.Endpoints.Select(item => item.Node)
            .FirstOrDefault(item => item.Id.StartsWith("cell:", StringComparison.Ordinal));
    }

    private void Focus_Click(object sender, RoutedEventArgs e)
    {
        if (service is null || Surface.Diagram is not { } diagram || FocusCell() is not { } cell ||
            Result?.Modules.FirstOrDefault(module => module.Name == diagram.ModuleName) is not { } module)
        {
            return;
        }
        var local = service.CreateNeighborhood(module, diagrams[module.Name], cell.Id);
        history.Push(new(diagram, Surface.Selection, TraceEndpoints.SelectedItem as TraceEndpoint,
            zoom, Viewport.HorizontalOffset, Viewport.VerticalOffset));
        ShowModule(module.Name, local);
        Surface.Select(local.Nodes.Single(node => node.Id == cell.Id));
    }

    private void ScheduleViewport(Action action)
    {
        var request = ++viewportRequest;
        Dispatcher.InvokeAsync(() =>
        {
            if (request == viewportRequest)
            {
                action();
            }
        }, DispatcherPriority.Loaded);
    }

    internal void ActivateNode(HdlDiagramNode node)
    {
        if (Result?.Modules.Any(module => module.Name == node.Type) == true)
        {
            NavigateModule(node.Type);
        }
        else if (!stale && node.Source is { } source)
        {
            SourceRequested?.Invoke(source);
        }
    }

    private string Describe(HdlDiagramNode node)
    {
        var cell = Result?.Modules.FirstOrDefault(item => item.Name == (string?)Modules.SelectedItem)?.Cells
            .FirstOrDefault(item => "cell:" + item.Name == node.Id);
        return node.Label + "\n类型：" + node.Type + "\n\n" + string.Join("\n", node.Inputs.Concat(node.Outputs)
            .Select(pin => $"{pin.Direction}  {pin.Name} [{pin.Bits.Length}]"))
            + (cell is null ? "" : "\n\n参数\n" + string.Join("\n", cell.Parameters.Select(pair => pair.Key + " = " + pair.Value)))
            + "\n\n" + node.Source;
    }

    private void UpdateViewport()
    {
        if (Viewport.ViewportWidth > 0 && Viewport.ViewportHeight > 0)

        {
            Surface.SetViewport(new Rect(Viewport.HorizontalOffset / zoom, Viewport.VerticalOffset / zoom,
                            Viewport.ViewportWidth / zoom, Viewport.ViewportHeight / zoom), zoom);
        }
    }

    private void SetZoom(double value)
    {
        var requested = Math.Clamp(value, .000001, 3);
        if (zoom == requested && Surface.LayoutTransform is ScaleTransform)
        {
            return;
        }
        zoom = requested;
        Surface.LayoutTransform = new ScaleTransform(zoom, zoom);
        ZoomText.Text = zoom < .01 ? $"{zoom * 100:0.####}%" : $"{zoom:P0}";
        UpdateViewport();
    }

    private void Fit()
    {
        if (Surface.Diagram is { } diagram && Viewport.ActualWidth > 25 && Viewport.ActualHeight > 25)
        {
            SetZoom(Math.Min(1, Math.Min((Viewport.ActualWidth - 25) / diagram.Width, (Viewport.ActualHeight - 25) / diagram.Height)));
        }
    }

    private void Viewport_Wheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            return;
        }
        var point = e.GetPosition(Viewport);
        var ratio = zoom < .08 ? 1.8 : 1.15;
        var old = zoom;
        SetZoom(zoom * (e.Delta > 0 ? ratio : 1 / ratio));
        Viewport.ScrollToHorizontalOffset((Viewport.HorizontalOffset + point.X) * zoom / old - point.X);
        Viewport.ScrollToVerticalOffset((Viewport.VerticalOffset + point.Y) * zoom / old - point.Y);
        e.Handled = true;
    }

    private static string[] Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private void Generate_Click(object sender, RoutedEventArgs e) => GenerateRequested?.Invoke(this, EventArgs.Empty);
    private void Edit_Click(object sender, RoutedEventArgs e) => EditRequested?.Invoke(this, EventArgs.Empty);
    private void Export_Click(object sender, RoutedEventArgs e) => ExportRequested?.Invoke(this, EventArgs.Empty);
    private void Log_Click(object sender, RoutedEventArgs e) => LogRequested?.Invoke(this, EventArgs.Empty);
    private void Source_Click(object sender, RoutedEventArgs e)
    {
        if (!stale && SelectedSource is { } source)
        {
            SourceRequested?.Invoke(source);
        }
    }
    private void Module_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!changingModule && Modules.SelectedItem is string module)
        {
            NavigateModule(module);
        }
    }
    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (history.TryPop(out var state))
        {
            ShowModule(state.Diagram.ModuleName, state.Diagram);
            Surface.Select(state.Selection);
            SetTraceEndpoint(state.Endpoint);
            ScheduleViewport(() =>
            {
                SetZoom(state.Zoom);
                Viewport.UpdateLayout();
                Viewport.ScrollToHorizontalOffset(state.HorizontalOffset);
                Viewport.ScrollToVerticalOffset(state.VerticalOffset);
            });
        }
    }
    private void Fit_Click(object sender, RoutedEventArgs e) => Fit();
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(zoom * 1.2);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(zoom / 1.2);
}
