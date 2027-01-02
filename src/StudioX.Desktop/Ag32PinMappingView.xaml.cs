namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;

/// <summary>展示基础映射状态；不生成工具参数或持有设备。</summary>
public partial class Ag32PinMappingView : UserControl
{
    private bool? plannerVisible;
    private bool plannerBusy;
    internal event Action<Ag32PinPlanningView>? PlannerCreated;
    internal Ag32PinPlanningView? ExistingPlanner => PlannerHost.Child as Ag32PinPlanningView;

    // 非 AG32 工程以及仅查看工程详情时不创建整套外设表单。切换标签复用同一份草稿。
    internal Ag32PinPlanningView Planner
    {
        get
        {
            if (ExistingPlanner is { } existing)
            {
                return existing;
            }
            var view = new Ag32PinPlanningView { Visibility = Visibility.Collapsed };
            PlannerHost.Child = view;
            view.SetBusy(plannerBusy);
            PlannerCreated?.Invoke(view);
            UpdateToolsLayout();
            return view;
        }
    }

    public Ag32PinMappingView()
    {
        InitializeComponent();
        PlannerCreated += view => view.ProjectToolsButton.Click += (_, _) => ToolsPanel.IsExpanded = !ToolsPanel.IsExpanded;
        ToolsPanel.Expanded += (_, _) => UpdateToolsLayout();
        ToolsPanel.Collapsed += (_, _) => UpdateToolsLayout();
        SizeChanged += (_, _) => UpdateToolsLayout();
    }

    private void UpdateToolsLayout()
    {
        var hasPlanner = plannerVisible == true;
        Grid.SetRow(ToolsPanel, hasPlanner ? 2 : 1);
        ToolsPanel.Visibility = hasPlanner && !ToolsPanel.IsExpanded ? Visibility.Collapsed : Visibility.Visible;
        ToolsScroll.MaxHeight = hasPlanner ? Math.Min(205, ActualHeight * 0.35) : double.PositiveInfinity;
        if (ExistingPlanner is { } view)
        {
            view.ProjectToolsButton.Content = ToolsPanel.IsExpanded ? "收起状态" : "构建状态";
        }
    }

    public event EventHandler? EnableRequested;
    public event EventHandler? SchematicRequested;
    public event EventHandler? WorkflowRequested;
    public event EventHandler? OpenRequested;
    public event EventHandler? ExportConfigurationRequested;
    public event EventHandler? ImportConfigurationFileRequested;
    public event EventHandler? ImportConfigurationProjectRequested;
    public event EventHandler? LicenseRequested;
    public event EventHandler? DownloadToolsRequested;
    public event EventHandler? LicenseGuideRequested;

    public void SetState(bool enabled, bool customLogic, bool busy, string details, bool missingSource = false)
    {
        DescriptionText.Text = customLogic
            ? "联合构建 MCU 固件与 FPGA 位流；需配置 Supra 许可。"
            : "编译与下载包含固件和引脚映射；需配置 Supra 许可。";
        StatusText.Text = details;
        EnableButton.Visibility = (!enabled || missingSource) && !customLogic ? Visibility.Visible : Visibility.Collapsed;
        EnableButton.Content = enabled && missingSource ? "恢复 .ve 模板" : "启用基础映射";
        EnableButton.IsEnabled = !busy;
        OpenButton.IsEnabled = (customLogic || enabled) && !missingSource && !busy;
        SchematicButton.Visibility = customLogic ? Visibility.Visible : Visibility.Collapsed;
        SchematicButton.IsEnabled = !busy;
        InterconnectButton.Visibility = customLogic ? Visibility.Visible : Visibility.Collapsed;
        InterconnectButton.IsEnabled = !busy && !missingSource;
        WorkflowButton.Visibility = customLogic ? Visibility.Visible : Visibility.Collapsed;
        WorkflowButton.IsEnabled = !busy;
        LicenseButton.IsEnabled = !busy;
        var visible = (enabled || customLogic) && !missingSource;
        ImportConfigurationButton.Visibility = ExportConfigurationButton.Visibility = PlannerHost.Visibility =
            visible ? Visibility.Visible : Visibility.Collapsed;
        ImportConfigurationButton.IsEnabled = ExportConfigurationButton.IsEnabled = visible && !busy;
        if (plannerVisible != visible)
        {
            plannerVisible = visible;
            ToolsPanel.IsExpanded = !visible;
            UpdateToolsLayout();
        }
        plannerBusy = busy;
        ExistingPlanner?.SetBusy(busy);
    }

    private void Enable_Click(object sender, RoutedEventArgs e) => EnableRequested?.Invoke(this, EventArgs.Empty);
    private void Schematic_Click(object sender, RoutedEventArgs e) => SchematicRequested?.Invoke(this, EventArgs.Empty);
    private void Workflow_Click(object sender, RoutedEventArgs e) => WorkflowRequested?.Invoke(this, EventArgs.Empty);
    private void Open_Click(object sender, RoutedEventArgs e) => OpenRequested?.Invoke(this, EventArgs.Empty);
    private void ImportConfiguration_Click(object sender, RoutedEventArgs e)
    {
        var menu = ImportConfigurationButton.ContextMenu;
        menu.PlacementTarget = ImportConfigurationButton;
        menu.IsOpen = true;
    }
    private void ImportConfigurationFile_Click(object sender, RoutedEventArgs e) => ImportConfigurationFileRequested?.Invoke(this, EventArgs.Empty);
    private void ImportConfigurationProject_Click(object sender, RoutedEventArgs e) => ImportConfigurationProjectRequested?.Invoke(this, EventArgs.Empty);
    private void ExportConfiguration_Click(object sender, RoutedEventArgs e) => ExportConfigurationRequested?.Invoke(this, EventArgs.Empty);
    private void License_Click(object sender, RoutedEventArgs e) => LicenseRequested?.Invoke(this, EventArgs.Empty);
    private void DownloadTools_Click(object sender, RoutedEventArgs e) => DownloadToolsRequested?.Invoke(this, EventArgs.Empty);
    private void LicenseGuide_Click(object sender, RoutedEventArgs e) => LicenseGuideRequested?.Invoke(this, EventArgs.Empty);
}
