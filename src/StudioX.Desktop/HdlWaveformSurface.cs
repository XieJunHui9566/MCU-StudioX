namespace StudioX.Desktop;

using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using StudioX.Engine.Hdl;

/// <summary>在可见时间窗口内绘制 VCD，时间轴和信号名称不随对应方向的滚动消失。</summary>
public sealed class HdlWaveformSurface : FrameworkElement
{
    internal readonly record struct SignalRow(HdlWaveSignal Signal, int? Bit = null)
    {
        internal bool IsBus => Bit is null && Signal.Width > 1;
        internal string FullName => Bit is int bit ? Signal.BitName(bit) : Signal.Name;
        internal HdlWaveTrace Trace => Bit is int bit ? Signal.GetBitTrace(bit) : Signal.GetTrace();
    }

    private readonly record struct SignalGroup(HdlWaveSignal Signal, int FirstRow, int ChildCount, int FirstOrdinal);
    internal readonly record struct CursorPosition(long Tick, SignalRow? Row, bool Snapped);
    internal sealed class MeasurementCursor
    {
        internal MeasurementCursor(int number)
        {
            var label = "";
            for (; number > 0; number = (number - 1) / 26)
            {
                label = (char)('A' + (number - 1) % 26) + label;
            }
            Label = label;
        }

        public string Label
        {
            get;
        }
        internal CursorPosition? Position
        {
            get; set;
        }
    }

    private const double RulerHeight = 52;
    private const double RowHeight = 34;
    private const double SnapRadius = 8;
    private static readonly Brush PlotBackground = new SolidColorBrush(Color.FromRgb(20, 27, 39));
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(55, 65, 80)), 1);
    private static readonly Pen DisclosurePen = new(Brushes.WhiteSmoke, 1.6);
    private static readonly Pen LevelPen = new(Brushes.LightGreen, 1.4);
    private static readonly Pen UnknownPen = new(Brushes.OrangeRed, 1.4);
    private static readonly Pen ImpedancePen = new(Brushes.Gold, 1.4);
    private static readonly Pen DensePen = new(Brushes.LightSteelBlue, 20);
    private static readonly Pen ActiveCursorPen = new(Brushes.DeepSkyBlue, 1.5);
    private static readonly Pen ReferenceCursorPen = new(Brushes.Violet, 1.5) { DashStyle = DashStyles.Dash };
    private static readonly Pen OtherCursorPen = new(Brushes.LightSlateGray, 1);
    private static readonly Brush IntervalBrush = new SolidColorBrush(Color.FromArgb(36, 110, 170, 226));
    private static readonly Typeface WaveFont = new("Consolas");
    private readonly DrawingVisual cursorLayer = new();
    private readonly Dictionary<(string, Brush, double), DrawingGroup> labelDrawings = new();
    private double textSize;
    private double pixelsPerDip;

    private HdlWaveform? waveform;
    private readonly List<SignalGroup> groups = [];
    private readonly HashSet<HdlWaveSignal> expanded = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<HdlWaveSignal> collapsedFilterMatches = new(ReferenceEqualityComparer.Instance);
    private string filter = "";
    private int rowCount;
    private MeasurementCursor[] cursors = [];
    private readonly List<(Rect Bounds, MeasurementCursor Cursor)> markerLabels = [];
    private int cursorSequence;
    private bool draggingCursor;
    private double dragStartX;
    private SignalRow? draggedRow;
    private long? draggedMarkerTick;
    private bool markerMoved;
    private double verticalOffset;
    private double viewportHeight;
    private double PlotFontSize => (double)GetValue(TextElement.FontSizeProperty);
    private double LabelWidth => Math.Min(ActualWidth * .40, Math.Max(260, PlotFontSize * 26));
    private double PlotWidth => Math.Max(1, ActualWidth - LabelWidth);
    internal long StartTick
    {
        get; private set;
    }
    internal long SpanTicks
    {
        get; private set;
    }
    internal MeasurementCursor? ActiveCursor
    {
        get; private set;
    }
    internal MeasurementCursor? ReferenceCursor
    {
        get; private set;
    }
    internal IReadOnlyList<MeasurementCursor> MeasurementCursors => cursors;
    internal HdlWaveValues.Radix Radix
    {
        get; private set;
    }

    internal void ChangeRadix(HdlWaveValues.Radix radix)
    {
        Radix = radix;
        InvalidateVisual();
        UpdateMeasurement();
    }

    internal void GoToTick(long tick, bool edge)
    {
        if (waveform is null || tick < 0 || tick > waveform.EndTick || ActiveCursor is not { } cursor)
        {
            return;
        }
        StopCursorDrag();
        cursor.Position = new(tick, cursor.Position?.Row, edge);
        UpdateMeasurement();
    }

    internal bool SnapToEdges { get; set; } = true;
    internal bool HasCursors => cursors.Any(cursor => cursor.Position.HasValue);
    internal decimal CursorFraction => ActiveCursor?.Position is { Tick: var tick } && SpanTicks > 0 && IsInWindow(tick)
        ? (decimal)(tick - StartTick) / SpanTicks : .5m;
    internal event Action? MeasurementChanged;

    public HdlWaveformSurface() => AddVisualChild(cursorLayer);
    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? cursorLayer : throw new ArgumentOutOfRangeException(nameof(index));

    internal void SetWaveform(HdlWaveform? value, string filter)
    {
        waveform = value;
        expanded.Clear();
        SetTimeWindow(0, value?.EndTick ?? 0);
        Filter(filter);
        ClearCursors();
    }

    internal string ActiveSample => ActiveCursor?.Position is { Row: { } row, Tick: var tick }
        ? $"{row.FullName}{(row.Bit is null ? $" [{row.Signal.Width}]" : "")} = {ValueAt(row, tick)}" : "";

    internal void SelectCursor(MeasurementCursor cursor)
    {
        if (ActiveCursor == cursor)
        {
            return;
        }
        if (ReferenceCursor == cursor)
        {
            ReferenceCursor = ActiveCursor;
        }
        ActiveCursor = cursor;
        UpdateMeasurement();
    }

    internal void SelectReference(MeasurementCursor cursor)
    {
        if (cursor == ReferenceCursor)
        {
            return;
        }
        if (cursor == ActiveCursor)
        {
            if (ReferenceCursor is null)
            {
                UpdateMeasurement();
                return;
            }
            ActiveCursor = ReferenceCursor;
        }
        ReferenceCursor = cursor;
        UpdateMeasurement();
    }

    internal void AddCursor()
    {
        StopCursorDrag();
        if (ReferenceCursor?.Position is null && ActiveCursor?.Position is not null)
        {
            ReferenceCursor = ActiveCursor;
        }
        var cursor = new MeasurementCursor(++cursorSequence);
        cursors = [.. cursors, cursor];
        ActiveCursor = cursor;
        ReferenceCursor ??= cursors.FirstOrDefault(item => item != cursor);
        UpdateMeasurement();
    }

    internal void RemoveActiveCursor()
    {
        StopCursorDrag();
        var removed = ActiveCursor;
        cursors = cursors.Where(cursor => cursor != removed).ToArray();
        if (cursors.Length == 0)
        {
            ClearCursors();
            return;
        }
        ActiveCursor = ReferenceCursor ?? cursors[0];
        ReferenceCursor = cursors.FirstOrDefault(cursor => cursor != ActiveCursor && cursor.Position.HasValue)
            ?? cursors.FirstOrDefault(cursor => cursor != ActiveCursor);
        UpdateMeasurement();
    }

    internal void ClearCursors()
    {
        StopCursorDrag();
        cursors = waveform is null ? [] : [new(1), new(2)];
        cursorSequence = cursors.Length;
        ActiveCursor = cursors.FirstOrDefault();
        ReferenceCursor = cursors.ElementAtOrDefault(1);
        UpdateMeasurement();
    }

    internal void Filter(string text)
    {
        StopCursorDrag();
        filter = text.Trim();
        collapsedFilterMatches.Clear();
        RebuildRows();
    }

    private void RebuildRows()
    {
        groups.Clear();
        rowCount = 0;
        int? requestedBit = null;
        var bracket = filter.LastIndexOf('[');
        if (bracket >= 0 && filter.EndsWith(']') &&
            int.TryParse(filter.AsSpan(bracket + 1, filter.Length - bracket - 2), out var bit))
        {
            requestedBit = bit;
        }
        foreach (var signal in waveform?.Signals ?? [])
        {
            var firstOrdinal = 0;
            int count;
            if (signal.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                count = expanded.Contains(signal) ? signal.Width : 0;
            }
            else if (requestedBit is int index && TryMatchBit(signal, index, out firstOrdinal))
            {
                // 精确到位的筛选直接显示该位，清除筛选后恢复用户原有的展开状态。
                count = collapsedFilterMatches.Contains(signal) ? 0 : 1;
            }
            else
            {
                continue;
            }
            groups.Add(new(signal, rowCount, count, firstOrdinal));
            rowCount += 1 + count;
        }
        MinHeight = RulerHeight + Math.Max(1, rowCount) * RowHeight;
        InvalidateVisual();
    }

    private bool TryMatchBit(HdlWaveSignal signal, int index, out int ordinal)
    {
        ordinal = 0;
        var left = signal.BitIndexAt(0);
        var right = signal.BitIndexAt(signal.Width - 1);
        if (signal.Width < 2 || index < Math.Min(left, right) || index > Math.Max(left, right))
        {
            return false;
        }
        ordinal = Math.Abs(left - index);
        return signal.BitName(index).Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    // 只为总线保存一项。展开宽总线时按可见行推算位号，无需为每一位创建控件或轨迹。
    private SignalGroup GroupAt(int row)
    {
        var low = 0;
        var high = groups.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (groups[middle].FirstRow <= row)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }
        return groups[low - 1];
    }

    private SignalRow? SignalAtRow(int row)
    {
        if (row < 0 || row >= rowCount)
        {
            return null;
        }
        var group = GroupAt(row);
        return row == group.FirstRow ? new(group.Signal)
            : new(group.Signal, group.Signal.BitIndexAt(group.FirstOrdinal + row - group.FirstRow - 1));
    }

    private int LabelRowAt(Point point) => point.X >= 0 && point.X < LabelWidth - Math.Min(65, LabelWidth / 3)
        && point.Y >= verticalOffset + RulerHeight ? (int)((point.Y - RulerHeight) / RowHeight) : -1;

    internal bool ToggleBusAt(Point point)
    {
        var index = LabelRowAt(point);
        if (SignalAtRow(index) is not { IsBus: true } row)
        {
            return false;
        }
        var set = row.Signal.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ? expanded : collapsedFilterMatches;
        if (!set.Add(row.Signal))
        {
            set.Remove(row.Signal);
        }
        RebuildRows();
        return true;
    }

    internal void SetTimeWindow(long start, long span)
    {
        StartTick = start;
        SpanTicks = span;
        InvalidateVisual();
    }

    internal void SetVerticalViewport(double offset, double height)
    {
        if (verticalOffset == offset && viewportHeight == height)
        {
            return;
        }
        verticalOffset = offset;
        viewportHeight = height;
        InvalidateVisual();
    }

    internal decimal FractionAt(double x) => (decimal)Math.Clamp((x - LabelWidth) / PlotWidth, 0, 1);
    internal double X(long tick) => LabelWidth + (SpanTicks == 0 ? 0 : (double)(tick - StartTick) / SpanTicks * PlotWidth);
    private bool IsInWindow(long tick) => tick >= StartTick && tick <= StartTick + SpanTicks;

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        var position = e.GetPosition(this);
        if (waveform is null || e.ChangedButton != MouseButton.Left)
        {
            return;
        }
        if (position.X < LabelWidth)
        {
            e.Handled = ToggleBusAt(position);
            if (e.Handled)
            {
                UpdateLabelHover(position);
            }
            return;
        }
        var ruler = position.Y < verticalOffset + RulerHeight;
        var row = ruler ? -1 : (int)((position.Y - RulerHeight) / RowHeight);
        var marker = ruler ? HitMarker(position) : null;
        dragStartX = position.X;
        markerMoved = false;
        draggedMarkerTick = null;
        if (marker is { } selected)
        {
            SelectCursor(selected);
            var cursor = selected.Position!.Value;
            draggedRow = cursor.Row;
            draggedMarkerTick = cursor.Tick;
        }
        else
        {
            draggedRow = SignalAtRow(row);
            PlaceCursor(position.X, draggedRow);
        }
        draggingCursor = CaptureMouse();
        Cursor = Cursors.SizeWE;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        if (draggingCursor && e.LeftButton == MouseButtonState.Pressed)
        {
            DragCursor(position.X);
            e.Handled = true;
        }
        else if (draggingCursor)
        {
            StopCursorDrag();
        }
        else if (HitMarker(position) is not null)
        {
            Cursor = Cursors.SizeWE;
        }
        else
        {
            UpdateLabelHover(position);
        }
    }

    private void UpdateLabelHover(Point point)
    {
        var index = LabelRowAt(point);
        var row = SignalAtRow(index);
        string? hint = row?.FullName;
        if (row is { IsBus: true })
        {
            Cursor = Cursors.Hand;
            hint += GroupAt(index).ChildCount == 0 ? " · 点击展开各位" : " · 点击收起各位";
        }
        else
        {
            ClearValue(CursorProperty);
        }
        if (!Equals(ToolTip, hint))
        {
            ToolTip = hint;
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (draggingCursor && e.ChangedButton == MouseButton.Left)
        {
            DragCursor(e.GetPosition(this).X);
            StopCursorDrag();
            e.Handled = true;
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        ResetCursorDrag();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!draggingCursor)
        {
            ClearValue(CursorProperty);
        }
    }

    private void StopCursorDrag()
    {
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }
        ResetCursorDrag();
    }

    private void ResetCursorDrag()
    {
        draggingCursor = false;
        draggedRow = null;
        draggedMarkerTick = null;
        ClearValue(CursorProperty);
    }

    private void DragCursor(double x)
    {
        if (draggedMarkerTick is long tick)
        {
            // 单击标签只切换光标。拖动时跟随鼠标的位移，避免标签偏移使读数跳动。
            if (!markerMoved && x == dragStartX)
            {
                return;
            }
            markerMoved = true;
            x = X(tick) + x - dragStartX;
        }
        PlaceCursor(x, draggedRow);
    }

    private MeasurementCursor? HitMarker(Point point)
    {
        if (ActualWidth < 4 || point.X < LabelWidth || point.Y < verticalOffset + RulerHeight - MarkerHeight || point.Y >= verticalOffset + RulerHeight)
        {
            return null;
        }
        foreach (var marker in markerLabels)
        {
            if (marker.Bounds.Contains(point))
            {
                return marker.Cursor;
            }
        }
        return null;
    }

    internal void MoveCursor(Point position, int row) => PlaceCursor(position.X, SignalAtRow(row));

    private void PlaceCursor(double x, SignalRow? row)
    {
        if (waveform is null || ActiveCursor is not { } cursor)
        {
            return;
        }
        var exact = StartTick + FractionAt(x) * SpanTicks;
        var edge = SnapToEdges && row is { } selected ? NearestEdge(selected.Trace, exact) : null;
        var position = new CursorPosition(edge ?? (long)decimal.Round(exact), row, edge.HasValue);
        if (cursor.Position != position)
        {
            cursor.Position = position;
            UpdateMeasurement();
        }
    }

    private long? NearestEdge(HdlWaveTrace trace, decimal target)
    {
        var previous = trace.LastChangeAt((long)decimal.Floor(target));
        var next = Math.Max(1, previous + 1);
        var limit = (decimal)SnapRadius * SpanTicks / (decimal)PlotWidth;
        while (previous > 0 && target - trace.TickAt(previous) <= limit && IsInWindow(trace.TickAt(previous)))
        {
            if (trace.ValueAt(previous) != trace.ValueAt(previous - 1))
            {
                break;
            }
            previous--;
        }
        while (next < trace.Count && trace.TickAt(next) - target <= limit && IsInWindow(trace.TickAt(next)))
        {
            if (trace.ValueAt(next) != trace.ValueAt(next - 1))
            {
                break;
            }
            next++;
        }
        var before = previous > 0 && IsInWindow(trace.TickAt(previous)) ? target - trace.TickAt(previous) : decimal.MaxValue;
        var after = next < trace.Count && IsInWindow(trace.TickAt(next)) ? trace.TickAt(next) - target : decimal.MaxValue;
        if (Math.Min(before, after) > limit)
        {
            return null;
        }
        return before <= after ? trace.TickAt(previous) : trace.TickAt(next);
    }

    private void UpdateMeasurement()
    {
        MeasurementChanged?.Invoke();
        DrawCursorLayer();
    }

    private string ValueAt(SignalRow row, long tick)
    {
        var trace = row.Trace;
        var index = trace.LastChangeAt(tick);
        return index < 0 ? "x" : FormatValue(row, trace.ValueAt(index));
    }

    private string FormatValue(SignalRow row, string value)
    {
        return row.IsBus ? HdlWaveValues.Format(value, row.Signal.Width, Radix) : value;
    }

    internal static string FormatTime(decimal ns)
    {
        var (unit, label) = ns switch
        {
            >= 1_000_000_000 => (1_000_000_000m, "s"),
            >= 1_000_000 => (1_000_000m, "ms"),
            >= 1_000 => (1_000m, "µs"),
            >= 1 or 0 => (1m, "ns"),
            >= .001m => (.001m, "ps"),
            _ => (.000001m, "fs")
        };
        return $"{ns / unit:0.###############} {label}";
    }

    protected override void OnRender(DrawingContext context)
    {
        var bottom = Math.Min(ActualHeight, verticalOffset + viewportHeight);
        context.DrawRectangle(PlotBackground, null, new Rect(RenderSize));
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (textSize != PlotFontSize || pixelsPerDip != dpi)
        {
            textSize = PlotFontSize;
            pixelsPerDip = dpi;
            labelDrawings.Clear();
        }
        DrawCursorLayer();
        if (waveform is null || bottom <= verticalOffset || ActualWidth < 4)
        {
            return;
        }

        var first = Math.Max(0, (int)(verticalOffset / RowHeight));
        var last = Math.Min(rowCount, (int)Math.Ceiling((bottom - RulerHeight) / RowHeight));
        for (var row = first; row < last; row++)
        {
            var entry = SignalAtRow(row)!.Value;
            var y = RulerHeight + row * RowHeight + 4;
            var valueWidth = Math.Min(65, LabelWidth / 3);
            var labelX = entry.Bit.HasValue ? 30 : 20;
            var label = entry.Bit is int bit ? $"[{bit}]" : entry.Signal.Name;
            if (entry.IsBus)
            {
                var mid = y + Math.Min(14, PlotFontSize * .66);
                if (GroupAt(row).ChildCount == 0)
                {
                    context.DrawLine(DisclosurePen, new(7, mid - 4), new(11, mid));
                    context.DrawLine(DisclosurePen, new(11, mid), new(7, mid + 4));
                }
                else
                {
                    context.DrawLine(DisclosurePen, new(5, mid - 2), new(9, mid + 2));
                    context.DrawLine(DisclosurePen, new(9, mid + 2), new(13, mid - 2));
                }
            }
            DrawText(context, label, labelX, y, Brushes.WhiteSmoke, LabelWidth - valueWidth - labelX - 4);
            context.DrawLine(GridPen, new(0, y + 29), new(ActualWidth, y + 29));
            DrawSignal(context, entry, y);
        }
        if (rowCount == 0)
        {
            DrawText(context, "没有匹配的信号", 8, RulerHeight + 6, Brushes.LightGray, ActualWidth - 16);
        }
        // 标尺固定在垂直视口顶部；仅刻度文字按可用宽度避让，网格始终对应所选时基。
        context.DrawRectangle(PlotBackground, null, new Rect(0, verticalOffset, ActualWidth, RulerHeight));
        DrawText(context, "信号", 6, verticalOffset + 6, Brushes.LightGray, LabelWidth / 2);
        DrawText(context, "值", LabelWidth - Math.Min(65, LabelWidth / 3), verticalOffset + 6, Brushes.LightGray, LabelWidth / 3);
        var end = StartTick + SpanTicks;
        var endLabel = FormatTime(end * waveform.NanosecondsPerTick);
        var endWidth = Math.Min(PlotWidth / 2, MakeText(endLabel, Brushes.LightGray).Width + 2);
        var nextLabelX = LabelWidth;
        var divisions = (int)Math.Min(10, SpanTicks);
        for (var i = 0; i <= divisions; i++)
        {
            var tick = StartTick + (divisions == 0 ? 0 : (long)((decimal)SpanTicks * i / divisions));
            var x = X(tick);
            context.DrawLine(GridPen, new(x, verticalOffset + RulerHeight - 5), new(x, bottom));
            if (i == divisions && divisions > 0)
            {
                DrawText(context, endLabel, ActualWidth - endWidth, verticalOffset + 6, Brushes.LightGray, endWidth);
                break;
            }
            var label = FormatTime(tick * waveform.NanosecondsPerTick);
            var width = MakeText(label, Brushes.LightGray).Width + 2;
            if (x >= nextLabelX && x + width + 6 < ActualWidth - endWidth)
            {
                DrawText(context, label, x + 2, verticalOffset + 6, Brushes.LightGray, width);
                nextLabelX = x + width + 8;
            }
        }
    }

    private void DrawCursorLayer()
    {
        // 独立保留光标和值列；移动光标时不重新提交波形路径、标尺或信号名。
        using var context = cursorLayer.RenderOpen();
        markerLabels.Clear();
        var bottom = Math.Min(ActualHeight, verticalOffset + viewportHeight);
        var top = verticalOffset + RulerHeight;
        if (waveform is null || bottom <= top || textSize <= 0 || ActualWidth < 4)
        {
            return;
        }
        var first = (int)(verticalOffset / RowHeight);
        var last = Math.Min(rowCount, (int)Math.Ceiling((bottom - RulerHeight) / RowHeight));
        var labelWidth = LabelWidth;
        var valueWidth = Math.Min(65, labelWidth / 3);
        var selected = ActiveCursor?.Position?.Tick ?? 0;
        context.PushClip(new RectangleGeometry(new Rect(0, top, ActualWidth, bottom - top)));
        for (var row = first; row < last; row++)
        {
            DrawText(context, ValueAt(SignalAtRow(row)!.Value, selected), labelWidth - valueWidth,
                RulerHeight + row * RowHeight + 4, Brushes.Gold, valueWidth - 5);
        }
        context.Pop();
        if (ActiveCursor?.Position is { Tick: var a } && ReferenceCursor?.Position is { Tick: var b })
        {
            var left = X(Math.Clamp(Math.Min(a, b), StartTick, StartTick + SpanTicks));
            var right = X(Math.Clamp(Math.Max(a, b), StartTick, StartTick + SpanTicks));
            context.DrawRectangle(IntervalBrush, null, new Rect(left, top, right - left, bottom - top));
        }
        var markerWidth = Math.Max(MarkerHeight + 2, PlotFontSize * (cursors[^1].Label.Length * .65 + 1));
        var slots = new bool[Math.Max(1, (int)(PlotWidth / markerWidth))];
        DrawMarkerLabel(context, ActiveCursor, ActiveCursorPen, slots, priority: true);
        DrawMarkerLabel(context, ReferenceCursor, ReferenceCursorPen, slots, priority: true);
        foreach (var cursor in cursors)
        {
            if (cursor != ActiveCursor && cursor != ReferenceCursor)
            {
                DrawCursorLine(context, cursor, OtherCursorPen, top, bottom);
                DrawMarkerLabel(context, cursor, OtherCursorPen, slots, priority: false);
            }
        }
        DrawCursorLine(context, ReferenceCursor, ReferenceCursorPen, top, bottom);
        DrawCursorLine(context, ActiveCursor, ActiveCursorPen, top, bottom);
    }

    private double MarkerHeight => Math.Min(28, Math.Max(18, PlotFontSize + 6));

    private void DrawCursorLine(DrawingContext context, MeasurementCursor? cursor, Pen pen, double top, double bottom)
    {
        if (cursor?.Position is { Tick: var tick } && IsInWindow(tick))
        {
            context.DrawLine(pen, new(X(tick), top), new(X(tick), bottom));
        }
    }

    private void DrawMarkerLabel(DrawingContext context, MeasurementCursor? cursor, Pen pen, bool[] slots, bool priority)
    {
        if (cursor?.Position is not { Tick: var tick } || !IsInWindow(tick))
        {
            return;
        }
        var x = X(tick);
        var width = PlotWidth / slots.Length;
        var slot = Math.Clamp((int)((x - LabelWidth) / width), 0, slots.Length - 1);
        if (priority && slots[slot] && slots.Length > 1)
        {
            // 参考光标与当前光标重叠时，把标签挪到旁边，线仍在原刻度。
            slot += slot == slots.Length - 1 ? -1 : 1;
        }
        if (slots[slot])
        {
            return;
        }
        slots[slot] = true;
        var bounds = new Rect(LabelWidth + slot * width + 1, verticalOffset + RulerHeight - MarkerHeight,
            Math.Max(0, width - 2), MarkerHeight);
        markerLabels.Add((bounds, cursor));
        context.DrawLine(pen, new(bounds.Left + bounds.Width / 2, bounds.Bottom - 2), new(x, bounds.Bottom));
        context.DrawRoundedRectangle(PlotBackground, pen, bounds, 3, 3);
        DrawText(context, cursor.Label, bounds.Left + 4, bounds.Top + 1, pen.Brush, bounds.Width - 5);
    }

    private void DrawSignal(DrawingContext context, SignalRow row, double y)
    {
        var trace = row.Trace;
        var end = StartTick + SpanTicks;
        var index = trace.LastChangeAt(StartTick);
        var left = LabelWidth;
        var width = PlotWidth;
        var scale = SpanTicks == 0 ? 0 : width / SpanTicks;
        var levels = new WaveStroke(LevelPen);
        var unknown = new WaveStroke(UnknownPen);
        var impedance = new WaveStroke(ImpedancePen);
        var dense = new WaveStroke(DensePen);
        double denseStart = -1;
        double denseEnd = -1;
        // -1 表示第一次赋值前的未知态。
        while (index < trace.Count)
        {
            var tick = index < 0 ? StartTick : trace.TickAt(index);
            if (tick > end)
            {
                break;
            }
            var next = index + 1;
            var nextTick = next < trace.Count ? trace.TickAt(next) : long.MaxValue;
            var rightTick = Math.Min(end, nextTick);
            var x = left + (Math.Max(StartTick, tick) - StartTick) * scale;
            var right = left + (rightTick - StartTick) * scale;
            var column = Math.Floor(x);
            if (index >= 0 && tick >= StartTick && next < trace.Count && nextTick <= end && Math.Floor(right) == column)
            {
                // 无法分辨多个边沿时合并连续像素；保留最后一个值，画到下一次可分辨的跳变。
                var boundary = decimal.Ceiling((decimal)Math.Clamp((column + 1 - left) / width, 0, 1) * SpanTicks);
                var last = trace.LastChangeAt(StartTick + (long)boundary - 1);
                if (column > denseEnd)
                {
                    FlushDense();
                    denseStart = Math.Max(left, column);
                }
                denseEnd = column + 1;
                index = Math.Max(next, last);
                continue;
            }
            if (x < denseEnd && right <= denseEnd + .5 && next < trace.Count)
            {
                // 密集像素与下一次赋值间不足半个可见像素，不额外创建电平路径。
                index = next;
                continue;
            }
            var value = index < 0 ? "x" : trace.ValueAt(index);
            var stroke = value.Contains('x') ? unknown : value.Contains('z') ? impedance : levels;
            if (!row.IsBus && stroke == levels)
            {
                var level = value == "1" ? y + 3 : y + 23;
                if (index > 0 && tick >= StartTick)
                {
                    stroke.Line(new(x, value == "1" ? y + 23 : y + 3), new(x, level));
                }
                stroke.Line(new(x, level), new(right, level));
            }
            else
            {
                stroke.Line(new(x, y + 3), new(right, y + 3));
                stroke.Line(new(x, y + 23), new(right, y + 23));
                if (tick >= StartTick)
                {
                    stroke.Line(new(x, y + 3), new(x + Math.Min(4, right - x), y + 23));
                }
                if (right - x > 22)
                {
                    DrawText(context, FormatValue(row, value), x + 5, y + 4, stroke.Pen.Brush, right - x - 7);
                }
            }
            index++;
        }
        FlushDense();
        levels.Draw(context);
        unknown.Draw(context);
        impedance.Draw(context);
        dense.Draw(context);

        void FlushDense()
        {
            if (denseStart >= 0)
            {
                dense.Line(new(denseStart, y + 13), new(Math.Min(ActualWidth, denseEnd), y + 13));
            }
        }
    }

    // 每个状态共用一条几何路径，避免密集跳变为每条线段创建独立的 WPF 绘图对象。
    private sealed class WaveStroke(Pen pen)
    {
        public Pen Pen => pen;
        private readonly StreamGeometry geometry = new();
        private StreamGeometryContext? path;
        private Point previous;

        public void Line(Point from, Point to)
        {
            if (path is null || previous != from)
            {
                path ??= geometry.Open();
                path.BeginFigure(from, false, false);
            }
            path.LineTo(to, true, false);
            previous = to;
        }

        public void Draw(DrawingContext context)
        {
            if (path is null)
            {
                return;
            }
            path.Close();
            geometry.Freeze();
            context.DrawGeometry(null, pen, geometry);
        }
    }

    private FormattedText MakeText(string text, Brush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, WaveFont,
            textSize, brush, pixelsPerDip);

    private void DrawText(DrawingContext context, string text, double x, double y, Brush brush, double width)
    {
        if (width < 1)
        {
            return;
        }
        var key = (text, brush, Math.Floor(width));
        if (!labelDrawings.TryGetValue(key, out var drawing))
        {
            if (labelDrawings.Count >= 1024)
            {
                labelDrawings.Clear();
            }
            var formatted = MakeText(text, brush);
            formatted.MaxTextWidth = key.Item3;
            formatted.MaxLineCount = 1;
            formatted.Trimming = TextTrimming.CharacterEllipsis;
            drawing = new DrawingGroup();
            using (var label = drawing.Open())
            {
                label.DrawText(formatted, new Point());
            }
            drawing.Freeze();
            labelDrawings.Add(key, drawing);
        }
        context.PushTransform(new TranslateTransform(x, y));
        context.DrawDrawing(drawing);
        context.Pop();
    }
}
