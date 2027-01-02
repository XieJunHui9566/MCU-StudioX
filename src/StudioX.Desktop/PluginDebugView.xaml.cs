namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Application.Plugins;
using StudioX.Engine.Debugging;

/// <summary>呈现经应用服务校验的只读扩展数据，不加载插件程序集。</summary>
public partial class PluginDebugView : UserControl
{
    private readonly PluginPanelRenderer renderer;
    public Action? RefreshRequested
    {
        get; set;
    }
    public PluginDebugView(string title, string identity, Action<string> log)
    {
        InitializeComponent();
        TitleText.Text = title;
        PluginIdentity.Text = identity;
        HeaderArea.SizeChanged += (_, _) =>
        {
            // 使用文档区实际宽度，大字号或双侧栏下不让右侧动作把标题压成单字列。
            var compact = HeaderArea.ActualWidth < RefreshButton.DesiredSize.Width + FontSize * 14;
            Grid.SetColumnSpan(Identity, compact ? 2 : 1);
            Grid.SetColumn(RefreshButton, compact ? 0 : 1);
            Grid.SetRow(RefreshButton, compact ? 1 : 0);
        };
        renderer = new PluginPanelRenderer((_, _) => Task.CompletedTask, log);
    }
    public void Update(PluginDebugViewUpdate update)
    {
        StateText.Text = update.Status;
        var hasDiagnostic = !string.IsNullOrWhiteSpace(update.Diagnostic);
        StateMark.SetResourceReference(Border.BorderBrushProperty, hasDiagnostic || update.State == DebugState.Faulted
            ? "DiagnosticError" : update.State == DebugState.Stopped ? "Accent" : "Muted");
        RefreshButton.IsEnabled = update.State == DebugState.Stopped;
        PanelHost.Content = update.Panel is null ? null : renderer.Render(update.Panel);
        DiagnosticText.Text = update.Diagnostic ?? "";
        DiagnosticText.Visibility = hasDiagnostic ? Visibility.Visible : Visibility.Collapsed;
    }
    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke();
}
