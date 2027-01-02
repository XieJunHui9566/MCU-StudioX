namespace StudioX.Desktop;

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using StudioX.Engine.Hdl;

/// <summary>编辑构建与仿真设置；实际工具调用由应用服务执行。</summary>
public partial class HdlWorkflowView : UserControl
{
    private bool loading;
    private sealed record TimingChoice(Ag32TimingOptimization Mode, string Label, string Description)
    {
        public string Hint => Description + " 保留原时序约束。";
    }
    private static readonly TimingChoice[] TimingChoices =
    [
        new(Ag32TimingOptimization.Fast, "快速", "时序检查通过后停止优化。"),
        new(Ag32TimingOptimization.Balanced, "均衡", "时序余量较小时继续优化。"),
        new(Ag32TimingOptimization.HighPerformance, "高性能", "额外比较多套布局，编译时间更长。")
    ];
    private static readonly (string Label, long Nanoseconds)[] TimeUnits =
        [("ns", 1), ("µs", 1000), ("ms", 1_000_000), ("s", 1_000_000_000)];
    public bool BuildDirty
    {
        get; private set;
    }
    public HdlSimulationResult? Result
    {
        get; private set;
    }
    public event EventHandler? SaveBuildRequested;
    public event EventHandler? RunRequested;
    public event EventHandler? SelectSignalsRequested;
    public event EventHandler? EditBenchRequested;
    public event EventHandler? CreateBenchRequested;
    public event EventHandler? LogRequested;
    public event EventHandler? WaveformRequested;
    public event EventHandler? ResultMarkedStale;
    public event EventHandler? TimingReportRequested;
    public HdlWorkflowView()
    {
        InitializeComponent();
        loading = true;
        TimingOptimization.ItemsSource = TimingChoices;
        TimingOptimization.SelectedValue = Ag32TimingOptimization.Balanced;
        DurationUnit.ItemsSource = TimeUnits.Select(unit => unit.Label).ToArray();
        DurationUnit.SelectedIndex = 0;
        loading = false;
    }
    public void Load(Ag32NativeBuildSettings build, HdlSimulationSettings simulation)
    {
        loading = true;
        BuildSources.Text = string.Join('\n', build.Sources);
        BuildIncludes.Text = string.Join('\n', build.IncludeDirectories);
        BuildDefines.Text = string.Join('\n', build.Defines);
        SdcFiles.Text = string.Join('\n', build.SdcFiles);
        TimingOptimization.SelectedValue = build.TimingOptimization;
        SimulationSources.Text = string.Join('\n', simulation.Sources);
        SimulationIncludes.Text = string.Join('\n', simulation.IncludeDirectories);
        SimulationDefines.Text = string.Join('\n', simulation.Defines);
        TestbenchFile.Text = simulation.TestbenchFile;
        TestbenchTop.Text = simulation.TestbenchTop;
        WaveformSignals.Text = string.Join('\n', simulation.WaveformSignals ?? []);
        LoadDuration(simulation.DurationNanoseconds);
        CaptureStart.Text = HdlWaveformSurface.FormatTime(simulation.CaptureStartNanoseconds);
        Timeout.Text = simulation.TimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        BuildDirty = false;
        SignalIssue.Visibility = Visibility.Collapsed;
        TimeIssue.Visibility = Visibility.Collapsed;
        loading = false;
    }
    public Ag32NativeBuildSettings ReadBuild() => new(1, Lines(BuildSources), Lines(BuildIncludes), Lines(BuildDefines), Lines(SdcFiles))
    {
        TimingOptimization = TimingOptimization.SelectedValue is Ag32TimingOptimization mode
            ? mode : throw new InvalidOperationException("请选择时序优化模式。")
    };
    internal void LoadDuration(long nanoseconds)
    {
        var index = Math.Max(0, Array.FindLastIndex(TimeUnits, unit => nanoseconds >= unit.Nanoseconds));
        DurationUnit.SelectedIndex = index;
        Duration.Text = ((decimal)nanoseconds / TimeUnits[index].Nanoseconds).ToString("0.#########", CultureInfo.CurrentCulture);
    }

    public HdlSimulationSettings? ReadSimulation()
    {
        var unit = TimeUnits[DurationUnit.SelectedIndex].Nanoseconds;
        var text = Duration.Text.Trim();
        if ((!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out var duration) &&
             !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out duration)) ||
            duration <= 0 || duration > (decimal)HdlSimulationSettings.MaximumDurationNanoseconds / unit ||
            duration * unit < 1 || decimal.Truncate(duration * unit) != duration * unit)
        {
            ShowTimeIssue("仿真时长上限须在 1 ns 至 1 小时之间，精确到整纳秒。", Duration);
            return null;
        }
        if (!HdlWaveValues.TryParseTick(CaptureStart.Text, 1, (long)(duration * unit) - 1, out var offset))
        {
            ShowTimeIssue("开始记录时间须早于时长上限，精确到整纳秒。例如 0 ns 或 10 ms。", CaptureStart);
            return null;
        }
        if (!int.TryParse(Timeout.Text, out var timeout) || timeout is < 1 or > HdlSimulationSettings.MaximumTimeoutSeconds)
        {
            ShowTimeIssue("运行超时须为 1 至 3600 秒的整数。", Timeout);
            return null;
        }
        return new(1, Lines(SimulationSources), Lines(SimulationIncludes), Lines(SimulationDefines),
            TestbenchFile.Text.Trim(), TestbenchTop.Text.Trim(), (long)(duration * unit), timeout)
        {
            CaptureStartNanoseconds = offset,
            WaveformSignals = Lines(WaveformSignals) is { Length: > 0 } signals ? signals : null
        };
    }

    internal void FocusTimeField(TextBox field)
    {
        ConfigurationPanel.IsExpanded = true;
        SimulationTab.IsSelected = true;
        // 保存/运行入口在此回调退出后才重新启用表单。
        Dispatcher.InvokeAsync(() =>
        {
            if (!field.IsVisible)
            {
                return;
            }
            field.Focus();
            field.SelectAll();
            field.BringIntoView();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    internal void ShowTimeIssue(string message, TextBox field)
    {
        TimeIssue.Text = message;
        TimeIssue.Visibility = Visibility.Visible;
        FocusTimeField(field);
    }
    public void SetWaveformSignals(string[] signals) => WaveformSignals.Text = string.Join('\n', signals);

    public void ShowSignalIssue(string message)
    {
        SignalIssue.Text = message;
        SignalIssue.Visibility = Visibility.Visible;
        ConfigurationPanel.IsExpanded = true;
        SimulationTab.IsSelected = true;
        SignalIssue.BringIntoView();
    }

    public void MarkBuildSaved() => BuildDirty = false;
    public void SetBusy(bool busy)
    {
        BuildSettingsPanel.IsEnabled = SimulationSettingsPanel.IsEnabled = !busy;
    }
    public void ClearResult(string message)
    {
        Result = null;
        Summary.Text = message;
        WaveformButton.IsEnabled = LogButton.IsEnabled = false;
    }
    public void ShowResult(HdlSimulationResult result)
    {
        Result = result;
        Summary.Text = $"{EndSummary(result)} · {result.Waveform.Signals.Length} 条数字信号 · {result.Warnings.Length} 条警告\nVCD：{result.VcdPath}" +
            (result.Warnings.Length == 0 ? "" : "\n" + string.Join("\n", result.Warnings.Take(3)));
        WaveformButton.IsEnabled = LogButton.IsEnabled = true;
    }

    internal static string EndSummary(HdlSimulationResult result)
    {
        var actual = HdlWaveformSurface.FormatTime(result.Waveform.EndTick * result.Waveform.NanosecondsPerTick);
        var limit = HdlWaveformSurface.FormatTime(result.Settings.DurationNanoseconds);
        if (result.ReachedTimeLimit)
        {
            return $"仿真在 {actual} 达到时长上限";
        }
        var cause = result.StopLocation is { } stop ? $"{stop.File} 第 {stop.Line} 行的 {stop.Task}" : "testbench";
        return $"{cause} 在 {actual} 结束仿真（设置上限 {limit}）";
    }
    private static string[] Lines(TextBox box) => box.Text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    private void BuildChanged(object sender, RoutedEventArgs e)
    {
        if (!loading)
        {
            BuildDirty = true;
        }
    }
    public void MarkStale()
    {
        if (Result is not null)
        {
            Summary.Text = "上次仿真快照：源码或配置已变化，请重新运行。\nVCD：" + Result.VcdPath;
            ResultMarkedStale?.Invoke(this, EventArgs.Empty);
        }
    }
    private void SimulationChanged(object sender, TextChangedEventArgs e)
    {
        if (!loading)
        {
            SignalIssue.Visibility = Visibility.Collapsed;
            TimeIssue.Visibility = Visibility.Collapsed;
            MarkStale();
        }
    }
    private void DurationUnitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loading)
        {
            TimeIssue.Visibility = Visibility.Collapsed;
            MarkStale();
        }
    }
    private void Waveform_Click(object sender, RoutedEventArgs e) => WaveformRequested?.Invoke(this, EventArgs.Empty);
    private void SaveBuild_Click(object sender, RoutedEventArgs e) => SaveBuildRequested?.Invoke(this, EventArgs.Empty);
    private void SelectSignals_Click(object sender, RoutedEventArgs e) => SelectSignalsRequested?.Invoke(this, EventArgs.Empty);
    private void Run_Click(object sender, RoutedEventArgs e) => RunRequested?.Invoke(this, EventArgs.Empty);
    private void EditBench_Click(object sender, RoutedEventArgs e) => EditBenchRequested?.Invoke(this, EventArgs.Empty);
    private void CreateBench_Click(object sender, RoutedEventArgs e) => CreateBenchRequested?.Invoke(this, EventArgs.Empty);
    private void Log_Click(object sender, RoutedEventArgs e) => LogRequested?.Invoke(this, EventArgs.Empty);
    private void TimingReport_Click(object sender, RoutedEventArgs e) => TimingReportRequested?.Invoke(this, EventArgs.Empty);
}
