namespace StudioX.Desktop;

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using StudioX.Engine.Debugging;
public partial class DebugToolsView : UserControl
{
    private bool mon51Mode;
    private bool picMode;

    internal void FitAddressColumns(double detailSize)
    {
        // WPF 在字号变化后可能沿用 DataGrid 的旧自动列宽。按实际调试字体为完整地址和四字节指令留宽。
        var typeface = new Typeface(Instructions.FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double WidthOf(string text) => Math.Ceiling(new FormattedText(text, CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, typeface, detailSize, Brushes.Black, dpi).Width) + 18;
        var address = WidthOf("0xFFFFFFFF");
        Frames.Columns[3].MinWidth = Math.Max(100, address);
        Instructions.Columns[1].MinWidth = Math.Max(105, address);
        Instructions.Columns[2].MinWidth = Math.Max(115, WidthOf("ff ff ff ff"));
    }
    public void ConfigurePic(bool enabled)
    {
        if (picMode == enabled)
        {
            return;
        }
        picMode = enabled;
        MemoryAddress.Text = enabled ? "0x20" : "0x20000000";
        MemoryHint.Text = enabled ? "PIC 文件寄存器为字节地址；程序反汇编使用程序字地址。" : "内存只读 · 每次读取 64 字节";
        WritePicMemory.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (enabled && RtosTab.IsSelected)
        {
            ShowWatches();
        }
        RtosTab.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        Frames.ToolTip = enabled ? "调用栈和局部变量取自 MDB；可用性受器件硬件栈和 XC8 调试信息限制。" : null;
    }
    public event Action<string>? PicMemoryWriteRequested;
    private void WritePicMemory_Click(object sender, RoutedEventArgs e) => PicMemoryWriteRequested?.Invoke(MemoryAddress.Text);
    public void ConfigureMon51()
    {
        mon51Mode = true;
        WatchExpression.Text = "$PC";
        ((TabItem)DetailTabs.Items[3]).Visibility = Visibility.Collapsed;
        RtosTab.Visibility = Visibility.Collapsed;
    }
    public void SetMon51StackHint(string text) => Frames.ToolTip = text;
    private DebugSnapshot? memorySnapshot;
    public DebugToolsView()
    {
        InitializeComponent();
        Watches.SelectionChanged += (_, _) => RemoveWatch.IsEnabled = Watches.SelectedItem is DebugVariable;
        Breakpoints.SelectionChanged += (_, _) =>
        {
            var selected = Breakpoints.SelectedItem as BreakpointRow;
            BreakpointActions.IsEnabled = selected is not null;
            EnableBreakpoint.Content = selected?.Enabled == true ? "禁用" : "启用";
        };
        Frames.SelectionChanged += (_, _) => UpdateDisassemblyControls();
        RtosView.ReadRequested += RequestFreeRtos;
    }

    private void DetailHeaders_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 切换字号或拖动分隔条不会触发页签选择事件；仅在布局变化时跟随，允许用户自由横向滚动。
        if ((e.ViewportWidthChange != 0 || e.ExtentWidthChange != 0) &&
            DetailTabs.SelectedItem is TabItem { IsVisible: true } selected)
        {
            selected.BringIntoView();
        }
    }
    public event Action<int>? FrameSelected;
    public event Action<string, bool>? WatchChanged;
    public event Action<string, bool?>? BreakpointChanged;
    public event Action<string>? BreakpointSettings;
    public event Action<SourceLocation>? Navigate;
    public event Action<string>? MemoryRequested;
    public void Refresh(DebugSnapshot snapshot, IReadOnlyList<SourceBreakpoint> points, IReadOnlyList<string> expressions, DebugState state, bool hardware = false)
    {
        BreakpointLogHint.Text = hardware ? "日志断点输出 · 实机数据" : "日志断点输出 · 模拟数据";
        Frames.ItemsSource = snapshot.Frames;
        Frames.SelectedItem = snapshot.Frames.FirstOrDefault(f => f.Level == snapshot.SelectedFrame);
        Locals.ItemsSource = snapshot.Locals;
        var selectedWatch = (Watches.SelectedItem as DebugVariable)?.Name;
        Watches.ItemsSource = expressions.Select(w => snapshot.Watches.FirstOrDefault(v => v.Name == w) ?? new DebugVariable(w, "暂停后读取")).ToArray();
        Watches.SelectedItem = Watches.Items.Cast<DebugVariable>().FirstOrDefault(w => w.Name == selectedWatch);
        WatchActions.IsEnabled = !mon51Mode || state == DebugState.Stopped;
        Locals.Opacity = Watches.Opacity = Frames.Opacity = state == DebugState.Running ? .55 : 1;
        var selected = (Breakpoints.SelectedItem as BreakpointRow)?.Id;
        var rows = points.Select(b => new BreakpointRow(b.Id, b.BoundLocation?.File ?? b.File, b.BoundLocation?.Line ?? b.Line, b.Enabled,
            !b.Enabled ? "已禁用" : b.Message ?? "等待调试绑定", b.Kind, b.Rule, b.HitCount,
            $"请求 {b.File}:{b.Line}" + (b.BoundLocation is { } location ? $"\n实际 {location.File}:{location.Line}" : "") +
            $"\n{b.Rule}\n已到达 {b.HitCount} 次，剩余跳过 {b.IgnoreRemaining} 次" +
            (b.LogMessage is null ? "" : "\n日志：" + b.LogMessage) + "\n" + b.Message, $"{b.File}:{b.Line}")).ToArray();
        Breakpoints.ItemsSource = rows;
        Breakpoints.SelectedItem = rows.FirstOrDefault(b => b.Id == selected);
        EditBreakpoint.IsEnabled = EnableBreakpoint.IsEnabled = DeleteBreakpoint.IsEnabled =
            state is DebugState.Disconnected or DebugState.Stopped or DebugState.Faulted;
        Frames.IsEnabled = ReadMemory.IsEnabled = state == DebugState.Stopped;
        WritePicMemory.IsEnabled = picMode && state == DebugState.Stopped;
        if (state != DebugState.Stopped)
        {
            Memory.Text = state == DebugState.Running ? "目标运行中，暂停后重新读取。" : "暂停后读取内存。";
        }
        else if (!ReferenceEquals(memorySnapshot, snapshot))
        {
            Memory.Text = "已暂停，输入地址后读取内存。";
        }
        memorySnapshot = snapshot;
        RefreshDisassembly(snapshot, state);
        RefreshFreeRtos(snapshot, state);
    }
    public void AppendOutput(string text)
    {
        Output.AppendText(text + "\n");
        if (Output.Text.Length > 160000)
        {
            Output.Text = "[较早调试输出已截断]\n" + Output.Text[^120000..];
        }
        Output.ScrollToEnd();
    }
    public void SetMemory(uint address, string hex)
    {
        var bytes = Convert.FromHexString(hex);
        Memory.Text = string.Join('\n', Enumerable.Range(0, (bytes.Length + 15) / 16).Select(row =>
            $"0x{address + row * 16:x8}  " + string.Join(' ', bytes.Skip(row * 16).Take(16).Select(b => b.ToString("X2", CultureInfo.InvariantCulture)))));
    }
    public void ShowBreakpoints() => DetailTabs.SelectedIndex = 2;
    public void ShowLocals() => DetailTabs.SelectedIndex = 1;
    public void ShowWatches() => DetailTabs.SelectedIndex = 0;
    public void AppendBreakpointLog(string text)
    {
        BreakpointOutput.AppendText(text + "\n");
        if (BreakpointOutput.Text.Length > 80000)
        {
            BreakpointOutput.Text = "[较早断点日志已截断]\n" + BreakpointOutput.Text[^60000..];
        }
        BreakpointOutput.ScrollToEnd();
    }
    public void ClearBreakpointLog() => BreakpointOutput.Clear();
    public void ShowBreakpointLog() => DetailTabs.SelectedIndex = 4;
    private void ClearBreakpointLog_Click(object sender, RoutedEventArgs e) => ClearBreakpointLog();
    private void EditBreakpoint_Click(object sender, RoutedEventArgs e)
    {
        if (Breakpoints.SelectedItem is BreakpointRow b)
        {
            BreakpointSettings?.Invoke(b.Id);
        }
    }
    private void DebugRow_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            e.Handled = ActivateDebugRow((DataGrid)sender, e.OriginalSource);
        }
    }
    private void DebugRow_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = ActivateDebugRow((DataGrid)sender, e.OriginalSource);
        }
    }
    private bool ActivateDebugRow(DataGrid grid, object source)
    {
        // 表头、滚动条及下方空白处的双击不能误操作上一次选中的行。
        if (source is not DependencyObject element || ItemsControl.ContainerFromElement(grid, element) is not DataGridRow row)
        {
            return false;
        }
        switch (row.Item)
        {
            case DebugFrame frame:
                FrameSelected?.Invoke(frame.Level);
                return true;
            case BreakpointRow point:
                Navigate?.Invoke(new(point.File, point.Line));
                return true;
            default:
                return false;
        }
    }
    private void AddWatch_Click(object sender, RoutedEventArgs e) => WatchChanged?.Invoke(WatchExpression.Text.Trim(), false);
    private void Watch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddWatch_Click(sender, e);
            e.Handled = true;
        }
    }
    private void RemoveWatch_Click(object sender, RoutedEventArgs e)
    {
        if (Watches.SelectedItem is DebugVariable variable)
        {
            WatchChanged?.Invoke(variable.Name, true);
        }
    }
    private void EnableBreakpoint_Click(object sender, RoutedEventArgs e)
    {
        if (Breakpoints.SelectedItem is BreakpointRow b)
        {
            BreakpointChanged?.Invoke(b.Id, !b.Enabled);
        }
    }
    private void DeleteBreakpoint_Click(object sender, RoutedEventArgs e)
    {
        if (Breakpoints.SelectedItem is BreakpointRow b)
        {
            BreakpointChanged?.Invoke(b.Id, null);
        }
    }
    private void ReadMemory_Click(object sender, RoutedEventArgs e) => MemoryRequested?.Invoke(MemoryAddress.Text);
}
