namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using StudioX.Engine;
using StudioX.Foundation;

public partial class Ag32InterconnectView
{
    private ListBox? origin;
    private Terminal? anchor;
    private Terminal? hover;
    private bool dragging;
    private Ag32InterconnectLink[]? proposal;
    private Point cursor;

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        origin = (ListBox)sender;
        anchor = (ItemsControl.ContainerFromElement(origin, e.OriginalSource as DependencyObject) as ListBoxItem)?.Content as Terminal;
        dragStart = editable && anchor is not null && (origin == Bits || anchor.Port?.Direction is "INPUT" or "OUTPUT")
            ? e.GetPosition(origin) : null;
    }

    private void MoveDrag(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            dragStart = null;
            return;
        }
        if (dragStart is not { } start || origin is null || anchor is null || sender != origin)
        {
            return;
        }
        var delta = e.GetPosition(origin) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }
        dragStart = null;
        dragging = true;
        var before = Message.Text;
        try
        {
            var result = DragDrop.DoDragDrop(origin, new DataObject("StudioX.Interconnect", anchor.Label), DragDropEffects.Link);
            if (result == DragDropEffects.None && proposal is not null)
            {
                Report(before);
            }
        }
        finally
        {
            dragging = false;
            hover = anchor = null;
            proposal = null;
            QueueWires();
        }
    }

    private void Drag_Leave(object sender, DragEventArgs e)
    {
        if (!dragging || new Rect(Board.RenderSize).Contains(e.GetPosition(Board)))
        {
            return;
        }
        hover = null;
        proposal = null;
        Report(notice);
        QueueWires();
    }

    private void Drag_Over(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (!dragging || anchor is null)
        {
            return;
        }
        var point = e.GetPosition(Wires);
        var list = origin == Bits ? Ports : Bits;
        var item = (ItemsControl.ContainerFromElement(list, e.OriginalSource as DependencyObject) as ListBoxItem)?.Content as Terminal;
        var redraw = hover != item || proposal is null && point != cursor;
        cursor = point;
        if (hover != item)
        {
            hover = item;
            proposal = null;
            if (item is null)
            {
                Report(notice);
            }
            else
            {
                var port = (origin == Bits ? item : anchor).Port;
                var gpio = (origin == Bits ? anchor : item).Label;
                if (port?.Direction is not ("INPUT" or "OUTPUT"))
                {
                    Report("手写连线和双向端口仅供查看。", true);
                }
                else
                {
                    var initial = port == Selected?.Port ? Initial.Text :
                        (Links.FirstOrDefault(l => l.Port.Name == port.Name)?.Initial ?? 0).ToString();
                    try
                    {
                        proposal = Propose(port, gpio, initial);
                        Report("松开鼠标连接   " + Describe(proposal.First(l => l.Port.Name == port.Name)));
                    }
                    catch (StudioXException ex)
                    {
                        Report(ex.Message, true);
                    }
                }
            }
        }
        if (proposal is not null)
        {
            e.Effects = DragDropEffects.Link;
        }
        if (redraw)
        {
            QueueWires();
        }
    }

    private void Drag_Drop(object sender, DragEventArgs e)
    {
        Drag_Over(sender, e);
        if (proposal is not null && (origin == Bits ? hover : anchor)?.Port is { } port)

        {
            Change(proposal, port.Name);
        }
    }

    private void Wires_SizeChanged(object sender, SizeChangedEventArgs e) => QueueWires();
    private void Scroll_Changed(object sender, ScrollChangedEventArgs e) => QueueWires();

    private void QueueWires()
    {
        if (pending || !IsLoaded || !Board.IsVisible)
        {
            return;
        }
        pending = true;
        Dispatcher.InvokeAsync(() =>
        {
            pending = false;
            if (Board.IsVisible)
            {
                DrawWires();
            }
        }, DispatcherPriority.Loaded);
    }

    private void DrawWires()
    {
        Wires.Children.Clear();
        var width = Wires.ActualWidth;
        if (width < 24)
        {
            return;
        }
        double? Center(ListBox list, object item)
        {
            if (list.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem row || !row.IsVisible)
            {
                return null;
            }
            var y = row.TranslatePoint(new Point(0, row.ActualHeight / 2), Wires).Y;
            return y >= 0 && y <= Wires.ActualHeight ? y : null;
        }

        var rows = Bits.Items.Cast<Terminal>().ToDictionary(b => b.Label);
        var preview = dragging ? proposal : null;
        var links = (preview ?? Links).ToDictionary(l => l.Port.Name);
        foreach (var target in Ports.Items.Cast<Terminal>().Where(t => t.Manual is not null || t.Port is not null && links.ContainsKey(t.Port.Name))
                     .OrderBy(t => t == Selected))
        {
            var link = target.Port is null ? null : links.GetValueOrDefault(target.Port.Name);
            var gpio = target.Manual?.Gpio ?? link?.Gpio;
            if (gpio is null || Center(Ports, target) is not { } y2)
            {
                continue;
            }
            var planned = preview is not null && target == (origin == Bits ? hover : anchor);
            var active = planned || preview is null && target == Selected;
            var brush = link is null ? "Muted" : link.ToLogic ? "Accent" : "DiagnosticSuccess";
            var count = link?.Width ?? 1;
            var joint = width * .66;
            var visible = false;
            var tooltip = link is null ? $"{gpio} ↔ {target.Manual!.Signal}" : Describe(link);
            void SelectWire()
            {
                pickedStart = false;
                Ports.SelectedItem = target;
                if (rows.TryGetValue(gpio, out var first))
                {
                    refreshing = true;
                    Bits.SelectedItem = first;
                    Bits.ScrollIntoView(first);
                    refreshing = false;
                }
                SelectTerminal();
                Ports.Focus();
            }

            for (var bit = 0; bit < count; bit++)
            {
                var pin = link?.Bit(bit) ?? gpio;
                if (!rows.TryGetValue(pin, out var source) || Center(Bits, source) is not { } y1)
                {
                    continue;
                }
                visible = true;
                var end = count > 1 ? joint : width - 3;
                var detail = link is null ? tooltip : $"{pin} {(link.ToLogic ? "→" : "←")} {link.Signal(bit)} · 第 {bit} 位";
                Curve(new(3, y1), new(end, y2), brush, active ? 2.8 : 1.8, detail, SelectWire, link is null || planned);
                Endpoint(false, y1, link?.ToLogic == false, brush);
            }
            if (!visible)
            {
                continue;
            }
            if (count > 1)
            {
                Curve(new(joint - 1, y2), new(width - 3, y2), brush, active ? 5 : 4, tooltip, SelectWire, planned);
                var badge = new Border
                {
                    Child = new TextBlock { Text = count + " 位" },
                    Padding = new Thickness(5, 1, 5, 1),
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.Hand,
                    ToolTip = tooltip
                };
                badge.SetResourceReference(Border.BackgroundProperty, "Surface");
                badge.SetResourceReference(Border.BorderBrushProperty, brush);
                badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetTop(badge, y2 - badge.DesiredSize.Height / 2);
                Canvas.SetLeft(badge, joint + (width - joint - badge.DesiredSize.Width) / 2 - 3);
                badge.MouseLeftButtonDown += (_, _) => SelectWire();
                Wires.Children.Add(badge);
            }
            Endpoint(true, y2, link?.ToLogic == true, brush);
        }

        if (!dragging || preview is not null || anchor is null || origin is null || Center(origin, anchor) is not { } y)
        {
            return;
        }
        var x = Math.Clamp(cursor.X, 3, width - 3);
        var left = origin == Bits ? new Point(3, y) : new Point(x, cursor.Y);
        var right = origin == Bits ? new Point(x, cursor.Y) : new Point(width - 3, y);
        Curve(left, right, hover is null ? "Accent" : "DiagnosticError", 3, "", null, true);
    }

    private void Curve(Point start, Point end, string color, double thickness, string hint, Action? choose, bool dashed)
    {
        var offset = (end.X - start.X) * .43;
        var geometry = new PathGeometry([new PathFigure(start,
            [new BezierSegment(new(start.X + offset, start.Y), new(end.X - offset, end.Y), end, true)], false)]);
        var path = new Path { Data = geometry, StrokeThickness = thickness, IsHitTestVisible = false };
        path.SetResourceReference(Shape.StrokeProperty, color);
        if (dashed)
        {
            path.StrokeDashArray = [3, 2];
        }
        Wires.Children.Add(path);
        if (choose is null || dragging)
        {
            return;
        }
        var hit = new Path { Data = geometry, StrokeThickness = 12, Stroke = Brushes.Transparent, ToolTip = hint, Cursor = Cursors.Hand };
        hit.MouseLeftButtonDown += (_, _) => choose();
        Wires.Children.Add(hit);
    }

    private void Endpoint(bool right, double y, bool arrow, string color)
    {
        var x = right ? Wires.ActualWidth - 1 : 1;
        var dx = right ? -10 : 10;
        Shape end = arrow
            ? new Polygon { Points = [new(x, y), new(x + dx, y - 6), new(x + dx, y + 6)] }
            : new Rectangle { Width = 7, Height = 7, RadiusX = 3.5, RadiusY = 3.5 };
        if (!arrow)
        {
            Canvas.SetLeft(end, right ? x - 6 : 0);
            Canvas.SetTop(end, y - 3.5);
        }
        end.SetResourceReference(Shape.FillProperty, color);
        end.IsHitTestVisible = false;
        Wires.Children.Add(end);
    }
}
