namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Foundation;

public partial class MainWindow
{
    /// <summary>通过真实按钮运行内置仿真器，验证波形及失效提示；此入口不访问硬件。</summary>
    public async Task RenderHdlWorkflowPreviewAsync(string output, string fixture)
    {
        var checks = new List<string>();
        void Check(bool condition, string text)
        {
            if (!condition)
            {
                throw new InvalidOperationException(text);
            }
            checks.Add(text);
        }
        async Task LayoutAsync()
        {
            UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.Loaded);
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.Render);
        }
        await OpenProjectAsync(fixture, CancellationToken.None);
        await ShowAg32PinMappingAsync(CancellationToken.None);
        Check(Ag32PinMapping.WorkflowButton.Visibility == Visibility.Visible, "自定义工程显示构建仿真入口");
        Ag32PinMapping.WorkflowButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await pendingOperation;
        Check(HdlWorkflowTab.IsSelected && HdlWorkflow.BuildSources.Text.Contains("user_logic.v"), "打开入口加载真实工程配置");
        HdlWorkflow.RunButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await pendingOperation;
        var result = HdlWorkflow.Result ?? throw new InvalidOperationException(HdlWorkflow.Summary.Text);
        var wave = result.Waveform;
        var page = HdlWaveformPage;
        var surface = page.Surface;
        Check(HdlWaveformTab.IsSelected && wave.EndTick > 0 && !HdlWorkflow.Summary.IsVisible, "真实 Icarus 结果自动打开独立波形文档");
        var selectiveCapture = result.Settings.WaveformSignals is { Length: > 0 };
        if (!selectiveCapture)
        {
            Check(wave.Signals.Any(signal => signal.Width > 1), "波形包含多位总线");
        }
        if (result.Settings.TestbenchTop == "tb_logic")
        {
            Check(wave.EndTick == 125000 && wave.Signals.Any(signal => signal.Width == 2), "标准夹具的时长和两位寄存器正确");
        }
        var bus = wave.Signals.FirstOrDefault(s => s.Width > 1 && s.Changes.Length > 1);
        if (bus is not null)
        {
            page.SignalFilter.Text = bus.Name;
            await LayoutAsync();
            var height = surface.MinHeight;
            var busLabel = new Point(10, 69);
            Check(surface.ToggleBusAt(busLabel) && surface.MinHeight > height, "点击总线名称展开位行");
            var index = bus.BitIndexAt(0);
            var bit = bus.GetBitTrace(index);
            var edge = bit.Count > 1 ? 1 : 0;
            surface.MoveCursor(new Point(surface.X(bit.TickAt(edge)), 0), 1);
            Check(surface.ActiveCursor?.Position?.Tick == bit.TickAt(edge) &&
                surface.ActiveSample == $"{bus.BitName(index)} = {bit.ValueAt(edge)}", "位行光标吸附及采样值与该位的真实边沿一致");
            if (bit.Count > 2)
            {
                var detailSpan = (decimal)(bit.TickAt(2) - bit.TickAt(1)) * 20;
                while (surface.SpanTicks > detailSpan && page.ZoomInButton.IsEnabled)

                {
                    page.ZoomInButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
            }
            await LayoutAsync();
            Render(this, Path.Combine(output, "waveform-bus.png"));
            page.FitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(surface.ToggleBusAt(busLabel) && surface.MinHeight == height, "再次点击折叠总线并恢复行数");
            page.SignalFilter.Text = bus.BitName(index);
            await LayoutAsync();
            Check(surface.MinHeight > height, "按完整位名筛选时直接显示匹配位");
            page.SignalFilter.Clear();
            surface.ClearCursors();
        }
        Check(page.SimulationEndPanel.IsVisible && HdlWorkflow.ReadSimulation()?.DurationNanoseconds == result.Settings.DurationNanoseconds,
            "波形页显示仿真结束原因且设置页时长单位正确往返");
        if (result.StopLocation is { } stop)
        {
            page.SimulationEndAction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pendingOperation;
            Check(SourceEditor.TextArea.Caret.Line == stop.Line && FindEditor(stop.File) is not null,
                "定位结束语句直接打开本次运行的源码行");
            ShowDocument(HdlWaveformTab);
        }
        foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light })
        {
            ApplyTheme(theme);
            await LayoutAsync();
            Render(this, Path.Combine(output, "waveform-" + theme.Id + ".png"));
        }
        Check(surface.SpanTicks == wave.EndTick && page.SignalScroll.ViewportHeight > page.ActualHeight * .65,
            "初始显示全程，图表占据文档大部分高度");
        Check(page.FullRangeHint.IsVisible && !page.TimeScroll.IsEnabled, "初始平移栏可见且明确显示全程");
        var width = surface.ActualWidth;
        page.ZoomInButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(surface.SpanTicks < wave.EndTick && surface.ActualWidth == width, "放大缩短可见时间范围，画布宽度稳定");
        await LayoutAsync();
        var track = (Track)page.TimeScroll.Template.FindName("PART_Track", page.TimeScroll);
        Check(page.TimeScroll.IsEnabled && !page.FullRangeHint.IsVisible && track.ActualWidth > width / 2 &&
            track.Thumb.ActualWidth >= 30 && track.ActualHeight >= 24, "平移轨道占据主要宽度，滑块与点击区域清晰");
        var initial = surface.StartTick;
        track.Thumb.RaiseEvent(new DragDeltaEventArgs(track.ActualWidth / 8, 0) { RoutedEvent = Thumb.DragDeltaEvent });
        Check(surface.StartTick > initial, "实际滑块拖动会移动可见时间窗口");
        page.TimeScroll.Value = 0;
        page.LaterButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(surface.StartTick == surface.SpanTicks / 10, "下一格按当前时基微调");
        page.EarlierButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(surface.StartTick == 0 && !page.EarlierButton.IsEnabled, "上一格返回起点并禁用越界操作");
        page.ZoomOutButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(surface.SpanTicks == wave.EndTick, "缩小恢复全程");
        Check(HandleTextMouseWheel(surface, 120, true) && surface.SpanTicks < wave.EndTick, "工作台将 Ctrl 滚轮路由到波形时基");
        Check(!HandleTextMouseWheel(surface, -120, false), "普通滚轮仍可上下浏览信号");
        page.SignalScroll.ScrollToBottom();
        await LayoutAsync();
        Check(page.SignalScroll.VerticalOffset == page.SignalScroll.ScrollableHeight, "可浏览末尾的匹配信号");
        page.SignalScroll.ScrollToTop();
        page.FitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var signal = wave.Signals.FirstOrDefault(s => s.Name.EndsWith(".sys_clock", StringComparison.Ordinal) && s.Changes.Length > 3)
            ?? wave.Signals.FirstOrDefault(s => s.Width == 1 && s.Changes.Length > 3)
            ?? wave.Signals.First(s => s.Changes.Length > 3);
        page.SignalFilter.Text = signal.Name;
        await LayoutAsync();
        Check(surface.MinHeight < 150, "按完整层级名称筛选信号");
        page.SignalFilter.Clear();
        page.Timebase.SelectedIndex = 0;
        Check(surface.SpanTicks == 10, "最小时基为一个原始 VCD tick 每格");
        page.TimeScroll.Value = page.TimeScroll.Maximum;
        Check(surface.StartTick + surface.SpanTicks == wave.EndTick, "水平滚动可查看末尾十个 tick");
        surface.MoveCursor(new Point(width, 0), 0);
        Check(page.CursorText.Text.Contains(HdlWaveformSurface.FormatTime(wave.EndTick * wave.NanosecondsPerTick)), "光标读数使用当前窗口的末尾时间");
        page.ZoomOutButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(surface.StartTick + surface.SpanTicks == wave.EndTick, "以末尾光标为锚点缩放");
        page.FitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(surface.StartTick == 0 && surface.SpanTicks == wave.EndTick, "显示全程同时复位时基与位置");
        var middle = selectiveCapture && signal.Changes.Length == 5 ? 3 : signal.Changes.Length / 2;
        var tick = signal.Changes[middle].Tick;
        var targetSpan = (decimal)(tick - signal.Changes[middle - 1].Tick) * 20;
        while (surface.SpanTicks > targetSpan && page.ZoomInButton.IsEnabled)
        {
            page.ZoomInButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        page.TimeScroll.Value = Math.Max(0, tick - surface.SpanTicks / 2);
        var before = signal.Changes[middle - 1].Tick;
        var row = Array.IndexOf(wave.Signals, signal);
        var offset = Math.Min(4, (surface.X(tick) - surface.X(before)) / 4);
        var nearBefore = new Point(surface.X(before) + offset, 0);
        var nearAfter = new Point(surface.X(tick) - offset, 0);
        var delta = HdlWaveformSurface.FormatTime((tick - before) * wave.NanosecondsPerTick);
        var cursorA = surface.MeasurementCursors[0];
        var cursorB = surface.MeasurementCursors[1];
        Check(page.SnapEdges.IsChecked == true && page.CursorSelector.SelectedItem == cursorA, "默认启用边沿吸附并选择 A 光标");
        page.SnapEdges.IsChecked = false;
        surface.MoveCursor(nearBefore, row);
        Check(cursorA.Position is { Snapped: false, Tick: var freeTick } && freeTick != before, "取消吸附可放在两个边沿之间");
        page.SnapEdges.IsChecked = true;
        surface.MoveCursor(nearAfter, row);
        page.CursorSelector.SelectedItem = cursorB;
        surface.MoveCursor(nearBefore, row);
        Check(cursorA.Position is { Snapped: true, Tick: var a } && a == tick &&
            cursorB.Position is { Snapped: true, Tick: var b } && b == before &&
            page.DeltaText.Text == "Δt " + delta, "两个光标独立命中跳变，反向放置仍读出相同脉宽");
        page.ClearCursorsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!surface.HasCursors && page.DeltaText.Text == "Δt —" && surface.ActiveCursor?.Label == "A", "清除全部光标并重选 A");
        cursorA = surface.MeasurementCursors[0];
        cursorB = surface.MeasurementCursors[1];
        surface.MoveCursor(nearBefore, row);
        page.CursorSelector.SelectedItem = cursorB;
        surface.MoveCursor(nearAfter, row);
        Check(page.DeltaText.Text == "Δt " + delta && page.CursorText.Text.Contains("(吸附)"), $"正向测量脉宽 {delta}");
        page.AddCursorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var cursorC = surface.ActiveCursor!;
        Check(cursorC.Label == "C" && ReferenceEquals(page.CursorSelector.SelectedItem, cursorC), "新光标加入后立即选中");
        var next = signal.Changes[middle + 1].Tick;
        surface.MoveCursor(new Point(surface.X(next), 0), row);
        page.ReferenceSelector.SelectedItem = cursorB;
        var secondDelta = HdlWaveformSurface.FormatTime((next - tick) * wave.NanosecondsPerTick);
        Check(cursorC.Position?.Tick == next && page.DeltaText.Text == "Δt " + secondDelta && cursorA.Position?.Tick == before,
            "可任选其它光标作为参考，第三个光标保留先前的读数");
        for (var i = 0; i < 29; i++)
        {
            page.AddCursorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            surface.MoveCursor(new Point(surface.X(tick), 0), row);
        }
        Check(page.CursorSelector.Items.Count == 32 && page.ReferenceSelector.Items.Count == 32 && surface.ActiveCursor?.Label == "AF",
            "可连续放置多于 26 个光标，重叠时仍可从下拉列表分别选择");
        page.RemoveCursorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(surface.MeasurementCursors.Count == 31 && cursorA.Position?.Tick == before && cursorC.Position?.Tick == next, "删除当前光标保留其它测量");
        page.ClearCursorsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        cursorA = surface.MeasurementCursors[0];
        cursorB = surface.MeasurementCursors[1];
        surface.MoveCursor(nearBefore, row);
        page.CursorSelector.SelectedItem = cursorB;
        surface.MoveCursor(nearAfter, row);
        page.AddCursorButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        surface.MoveCursor(new Point(surface.X(next), 0), row);
        page.CursorSelector.SelectedItem = cursorB;
        page.ReferenceSelector.SelectedItem = cursorA;
        page.SignalFilter.Text = signal.Name;
        page.ZoomInButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(page.DeltaText.Text == "Δt " + delta && cursorB.Position?.Tick == tick, "筛选和缩放保留精确的测量时间");
        page.ZoomOutButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        page.TimeScroll.Value = Math.Max(0, tick - surface.SpanTicks / 2);
        ApplyTheme(ThemeService.Dark);
        await LayoutAsync();
        Render(this, Path.Combine(output, "waveform-detail.png"));
        var accent = ThemeService.Dark with
        {
            Colors = new(ThemeService.Dark.Colors)
            {
                ["Accent"] = "#B8E986",
                ["OnAccent"] = "#163020"
            }
        };
        ApplyTheme(accent);
        System.Windows.Application.Current.Resources["WorkbenchFontSize"] = 18d;
        await LayoutAsync();
        Render(this, Path.Combine(output, "waveform-detail-large.png"));
        var start = surface.StartTick;
        await CloseWorkspaceTabAsync(HdlWaveformTab);
        ShowDocument(HdlWorkflowTab);
        HdlWorkflow.WaveformButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(HdlWaveformTab.IsSelected && start == surface.StartTick && page.DeltaText.Text == "Δt " + delta,
            "关闭波形后从配置页重开并保留时间窗口与测量");
        page.NextEdge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(cursorB.Position?.Tick == next, "下一边沿使用原始信号跳变");
        page.PreviousEdge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(cursorB.Position?.Tick == tick, "上一边沿返回原位置");
        page.ZoomInterval.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(surface.StartTick == Math.Min(tick, before) && surface.SpanTicks == Math.Abs(tick - before),
            "光标区间精确贴合时间窗口");
        page.TargetTime.Text = "0 ns";
        page.GoToTime.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(cursorB.Position?.Tick == 0 && surface.StartTick == 0, "输入时刻定位并滚入视野");
        page.Radix.SelectedIndex = 1;
        Check(surface.Radix == Engine.Hdl.HdlWaveValues.Radix.Hex, "波形和读数使用同一进制");
        ShowDocument(HdlWorkflowTab);
        HdlWorkflow.Duration.Text += "0";
        Check(HdlWorkflow.Summary.Text.Contains("上次仿真快照") && page.StaleText.Visibility == Visibility.Visible, "修改参数后两页均标记历史波形");
        HdlWorkflow.DurationUnit.SelectedItem = "ms";
        HdlWorkflow.Duration.Text = "0.125";
        Check(HdlWorkflow.ReadSimulation()?.DurationNanoseconds == 125_000, "小数毫秒准确换算为整纳秒");
        HdlWorkflow.LoadDuration(result.Settings.DurationNanoseconds);
        HdlWorkflow.ConfigurationPanel.IsExpanded = true;
        await LayoutAsync();
        Render(this, Path.Combine(output, "configuration.png"));
        RefreshAg32LogicUi(currentProjectManifest! with
        {
            Logic = null
        });
        Check(HdlWorkflowTab.Visibility == Visibility.Collapsed && HdlWaveformTab.Visibility == Visibility.Collapsed && HdlWorkflow.Result is null,
            "普通工程隐藏仿真入口及波形文档并清空旧结果");
        await JsonStore.WriteAsync(Path.Combine(output, "result.json"), new
        {
            passed = checks.Count,
            wave.EndTick,
            wave.NanosecondsPerTick,
            signalCount = wave.Signals.Length,
            checks
        });
    }
}
