namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StudioX.Engine.Hdl;
using MeasurementCursor = StudioX.Desktop.HdlWaveformSurface.MeasurementCursor;

/// <summary>将 VCD 时间窗口映射到可用宽度，横向滚动只改变窗口起点。</summary>
public partial class HdlWaveformView : UserControl
{
    private sealed record TimeScale(long Span, string Label);
    private HdlWaveform? waveform;
    private TimeScale[] standardScales = [];
    private decimal? wheelAnchor;
    private int wheelDelta;
    private bool updating;
    private bool updatingMeasurement;

    public HdlWaveformView()
    {
        InitializeComponent();
        Timebase.DisplayMemberPath = nameof(TimeScale.Label);
        Surface.MeasurementChanged += UpdateMeasurement;
    }

    public void SetWaveform(HdlWaveform? value)
    {
        waveform = value;
        TargetTime.Clear();
        TimeTools.IsEnabled = value is not null;
        wheelDelta = 0;
        Surface.SetWaveform(value, SignalFilter.Text);
        SignalScroll.ScrollToTop();
        StaleText.Visibility = Visibility.Collapsed;
        CursorTools.IsEnabled = MeasurementTools.IsEnabled = value is not null;
        var scales = new List<TimeScale>();
        if (value is not null)
        {
            // 1、2、5 档均对齐原始 VCD tick，全程档保留最后的不完整一格。
            for (decimal decade = 1; decade * 10 < value.EndTick; decade *= 10)
            {
                foreach (var step in new[] { 1, 2, 5 })
                {
                    var division = decade * step;
                    if (division * 10 < value.EndTick)
                    {
                        scales.Add(new((long)(division * 10), HdlWaveformSurface.FormatTime(division * value.NanosecondsPerTick) + "/格"));
                    }
                }
            }
            scales.Add(new(value.EndTick, "全程"));
        }
        Timebase.ItemsSource = standardScales = scales.ToArray();
        Timebase.SelectedIndex = scales.Count - 1;
    }

    public void MarkStale() => StaleText.Visibility = Visibility.Visible;

    private void CursorSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingMeasurement && CursorSelector.SelectedItem is MeasurementCursor cursor)
        {
            Surface.SelectCursor(cursor);
        }
    }

    private void ReferenceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingMeasurement && ReferenceSelector.SelectedItem is MeasurementCursor cursor)
        {
            Surface.SelectReference(cursor);
        }
    }

    private void SnapEdgesChanged(object sender, RoutedEventArgs e)
    {
        if (Surface is not null)
        {
            Surface.SnapToEdges = ((CheckBox)sender).IsChecked == true;
        }
    }

    private void ClearCursors_Click(object sender, RoutedEventArgs e) => Surface.ClearCursors();
    private void AddCursor_Click(object sender, RoutedEventArgs e) => Surface.AddCursor();
    private void RemoveCursor_Click(object sender, RoutedEventArgs e) => Surface.RemoveActiveCursor();

    private void UpdateMeasurement()
    {
        updatingMeasurement = true;
        if (!ReferenceEquals(CursorSelector.ItemsSource, Surface.MeasurementCursors))
        {
            CursorSelector.ItemsSource = ReferenceSelector.ItemsSource = Surface.MeasurementCursors;
        }
        var active = Surface.ActiveCursor;
        var reference = Surface.ReferenceCursor;
        CursorSelector.SelectedItem = active;
        ReferenceSelector.SelectedItem = reference;
        ReferenceSelector.IsEnabled = Surface.MeasurementCursors.Count > 1;
        updatingMeasurement = false;
        var scale = waveform?.NanosecondsPerTick ?? 0;
        string Readout(MeasurementCursor? cursor)
        {
            if (cursor is null)
            {
                return "";
            }
            return cursor.Position is { } position
                ? $"{cursor.Label} {HdlWaveformSurface.FormatTime(position.Tick * scale)}{(position.Snapped ? " (吸附)" : "")}"
                : $"{cursor.Label} —";
        }
        DeltaText.Text = active?.Position is { Tick: var a } && reference?.Position is { Tick: var b }
            ? "Δt " + HdlWaveformSurface.FormatTime(Math.Abs(b - a) * scale) : "Δt —";
        CursorText.Text = $"{Readout(active)}     {Readout(reference)}";
        SampleText.Text = Surface.ActiveSample;
        NavigationHint.Visibility = Visibility.Collapsed;
        ZoomInterval.IsEnabled = active?.Position is { Tick: var first } &&
            reference?.Position is { Tick: var second } && first != second;
        UpdateEdgeButtons();
        ClearCursorsButton.IsEnabled = Surface.HasCursors || (waveform is not null && Surface.MeasurementCursors.Count != 2);
    }

    private void RadixChanged(object sender, SelectionChangedEventArgs e) =>
        Surface?.ChangeRadix((HdlWaveValues.Radix)Radix.SelectedIndex);

    private void EdgeKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Surface is not null)
        {
            UpdateEdgeButtons();
        }
    }

    private void UpdateEdgeButtons()
    {
        var row = Surface.ActiveCursor?.Position?.Row;
        EdgeKind.IsEnabled = row is { IsBus: false };
        if (row is { IsBus: true } && EdgeKind.SelectedIndex != 0)
        {
            EdgeKind.SelectedIndex = 0;
        }
        PreviousEdge.IsEnabled = NextEdge.IsEnabled = row is not null;
    }

    private void Edge_Click(object sender, RoutedEventArgs e)
    {
        if (Surface.ActiveCursor?.Position is not { Row: { } row } position)
        {
            return;
        }
        var forward = sender == NextEdge;
        bool? rising = EdgeKind.SelectedIndex switch
        {
            1 => true,
            2 => false,
            _ => null
        };
        if (row.Trace.FindEdge(position.Tick, forward, rising) is long tick)

        {
            Navigate(tick, true);
        }
        else

        {
            ShowNavigationHint(forward ? "该信号后面没有匹配的边沿。" : "该信号前面没有匹配的边沿。");
        }
    }

    private void TargetTime_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }
        e.Handled = true;
        GoToTime_Click(sender, e);
    }

    private void GoToTime_Click(object sender, RoutedEventArgs e)
    {
        if (waveform is null)
        {
            return;
        }
        if (HdlWaveValues.TryParseTick(TargetTime.Text, waveform.NanosecondsPerTick, waveform.EndTick, out var tick))

        {
            Navigate(tick, false);
        }
        else

        {
            ShowNavigationHint($"请输入 0 到 {HdlWaveformSurface.FormatTime(waveform.EndTick * waveform.NanosecondsPerTick)} 之间的时间，步长为 {HdlWaveformSurface.FormatTime(waveform.NanosecondsPerTick)}，默认单位 ns。");
        }
    }

    private void ShowNavigationHint(string message)
    {
        NavigationHint.Text = message;
        NavigationHint.Visibility = Visibility.Visible;
    }

    private void Navigate(long tick, bool edge)
    {
        if (waveform is null)
        {
            return;
        }
        var span = Surface.SpanTicks;
        MoveWindow(Math.Clamp(tick - span / 2, 0, waveform.EndTick - span), span);
        Surface.GoToTick(tick, edge);
    }

    private void ZoomInterval_Click(object sender, RoutedEventArgs e)
    {
        if (waveform is null || Surface.ActiveCursor?.Position is not { Tick: var a } ||
            Surface.ReferenceCursor?.Position is not { Tick: var b } || a == b)
        {
            return;
        }
        var span = Math.Abs(b - a);
        // 自定义窗口严格对齐两端原始 tick，仅保留最近一次自定义档位。
        var scales = standardScales.Any(scale => scale.Span == span) ? standardScales :
            standardScales.Append(new(span, "光标区间")).OrderBy(scale => scale.Span).ToArray();
        Timebase.ItemsSource = scales;
        Timebase.SelectedIndex = Array.FindIndex(scales, scale => scale.Span == span);
        MoveWindow(Math.Min(a, b), span);
        NavigationHint.Visibility = Visibility.Collapsed;
    }

    private void TimebaseChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Timebase.SelectedItem is not TimeScale scale || waveform is null)
        {
            return;
        }
        var anchor = wheelAnchor ?? Surface.CursorFraction;
        var start = Surface.StartTick + decimal.Round((Surface.SpanTicks - scale.Span) * anchor);
        var maximum = waveform.EndTick - scale.Span;
        MoveWindow((long)Math.Clamp(start, 0, maximum), scale.Span);
    }

    private void MoveWindow(long start, long span)
    {
        var maximum = waveform!.EndTick - span;
        Surface.SetTimeWindow(start, span);
        updating = true;
        TimeScroll.Maximum = maximum;
        TimeScroll.LargeChange = Math.Max(1, span);
        TimeScroll.SmallChange = Math.Max(1, span / 10);
        TimeScroll.Value = Surface.StartTick;
        updating = false;
        TimeScroll.IsEnabled = FitButton.IsEnabled = ZoomOutButton.IsEnabled = maximum > 0;
        FullRangeHint.Visibility = maximum == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatePanButtons();
        ZoomInButton.IsEnabled = Timebase.SelectedIndex > 0;
    }

    private void TimeScrolled(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!updating && waveform is not null)
        {
            var maximum = waveform.EndTick - Surface.SpanTicks;
            var start = e.NewValue >= maximum ? maximum : (long)e.NewValue;
            Surface.SetTimeWindow(start, Surface.SpanTicks);
            UpdatePanButtons();
        }
    }

    private void UpdatePanButtons()
    {
        EarlierButton.IsEnabled = TimeScroll.Value > 0;
        LaterButton.IsEnabled = TimeScroll.Value < TimeScroll.Maximum;
    }

    private void Earlier_Click(object sender, RoutedEventArgs e) => TimeScroll.Value -= TimeScroll.SmallChange;
    private void Later_Click(object sender, RoutedEventArgs e) => TimeScroll.Value += TimeScroll.SmallChange;

    private void SignalsScrolled(object sender, ScrollChangedEventArgs e) =>
        Surface.SetVerticalViewport(e.VerticalOffset, e.ViewportHeight);

    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        Surface?.Filter(SignalFilter.Text);
        SignalScroll?.ScrollToTop();
    }

    internal bool HandleTimeWheel(DependencyObject? hit, int delta, bool control)
    {
        if (!control || hit != Surface || waveform is null)
        {
            return false;
        }
        wheelDelta += delta;
        var steps = wheelDelta / Mouse.MouseWheelDeltaForOneLine;
        wheelDelta %= Mouse.MouseWheelDeltaForOneLine;
        wheelAnchor = Surface.FractionAt(Mouse.GetPosition(Surface).X);
        Timebase.SelectedIndex = Math.Clamp(Timebase.SelectedIndex - steps, 0, Timebase.Items.Count - 1);
        wheelAnchor = null;
        return true;
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Timebase.SelectedIndex--;
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Timebase.SelectedIndex++;
    private void Fit_Click(object sender, RoutedEventArgs e) => Timebase.SelectedIndex = Timebase.Items.Count - 1;
}
