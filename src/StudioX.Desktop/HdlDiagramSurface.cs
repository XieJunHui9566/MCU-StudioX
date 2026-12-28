namespace StudioX.Desktop;

using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using StudioX.Engine.Hdl;

/// <summary>以单个绘图表面显示网表，避免每条连线和引脚都产生 WPF 控件。</summary>
public sealed class HdlDiagramSurface : FrameworkElement
{
    private sealed record Palette(Brush Body, Brush Outline, Brush Text, Brush Wire, Brush Bus);
    private static readonly Palette Dark = new(Brush("#233244"), Brush("#88A6C3"), Brush("#E7EDF6"), Brush("#8AA4BC"), Brush("#85B7D6"));
    private static readonly Palette Light = new(Brush("#F1F5FA"), Brush("#45617F"), Brush("#203246"), Brush("#586D84"), Brush("#24678C"));

    private static readonly DependencyProperty DiagramBackgroundProperty = DependencyProperty.Register(
        "DiagramBackground", typeof(Brush), typeof(HdlDiagramSurface),
        new FrameworkPropertyMetadata(Brush("#1E1F22"), FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty DiagramAccentProperty = DependencyProperty.Register(
        "DiagramAccent", typeof(Brush), typeof(HdlDiagramSurface),
        new FrameworkPropertyMetadata(Brush("#548AF7"), FrameworkPropertyMetadataOptions.AffectsRender));

    private HdlDiagram? diagram;
    private object? selection;
    private readonly Dictionary<HdlDiagramWire, Geometry> traces = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<HdlDiagramNode, ((Geometry Geometry, bool Filled)[] Shapes, HdlSchematicGlyph.Label[] Labels)> glyphs = new(ReferenceEqualityComparer.Instance);
    private Rect viewport = Rect.Empty;
    private double zoom = 1;
    private object? hovered;
    private IReadOnlySet<string>? traceNets;
    private HdlPoint? traceEndpoint;
    public event Action<object?>? SelectionChanged;
    public event Action<HdlDiagramNode>? NodeActivated;
    public HdlDiagram? Diagram => diagram;
    public object? Selection => selection;

    public HdlDiagramSurface()
    {
        SetResourceReference(DiagramBackgroundProperty, "Background");
        SetResourceReference(DiagramAccentProperty, "Accent");
        Focusable = true;
        MouseLeftButtonDown += (_, e) =>
        {
            Focus();
            Select(Hit(e.GetPosition(this)));
            if (e.ClickCount == 2 && selection is HdlDiagramNode node)
            {
                NodeActivated?.Invoke(node);
            }
            e.Handled = true;
        };
        MouseMove += (_, e) =>
        {
            var target = Hit(e.GetPosition(this));
            if (ReferenceEquals(hovered, target))
            {
                return;
            }
            hovered = target;
            ToolTip = target switch
            {
                HdlDiagramNode node => node.Label + "\n" + node.Type + (node.Source is null ? "" : "\n" + node.Source),
                HdlDiagramWire wire => wire.Label + "\n" + string.Join("\n", wire.BitMappings.Take(12)) +
                    (wire.BitMappings.Length > 12 ? "\n… 点击查看全部位连接" : ""),
                _ => null
            };
        };
        MouseLeave += (_, _) =>
        {
            hovered = null;
            ToolTip = null;
        };
    }

    public void SetDiagram(HdlDiagram? value)
    {
        diagram = value;
        Width = value?.Width ?? 600;
        Height = value?.Height ?? 400;
        traces.Clear();
        glyphs.Clear();
        hovered = null;
        ToolTip = null;
        Select(null);
    }

    internal void SetViewport(Rect rect, double scale)
    {
        if (viewport == rect && scale == zoom)
        {
            return;
        }
        viewport = rect;
        zoom = scale;
        InvalidateVisual();
    }

    public void Select(object? value)
    {
        selection = value;
        traceNets = null;
        traceEndpoint = null;
        InvalidateVisual();
        SelectionChanged?.Invoke(value);
    }

    internal void SetTraceHighlight(IReadOnlySet<string>? nets, HdlPoint? endpoint)
    {
        traceNets = nets;
        traceEndpoint = endpoint;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        var background = (Brush)GetValue(DiagramBackgroundProperty);
        var accent = (Brush)GetValue(DiagramAccentProperty);
        var dark = background is not SolidColorBrush solid || (solid.Color.R * 299 + solid.Color.G * 587 + solid.Color.B * 114) < 145000;
        var palette = dark ? Dark : Light;
        context.DrawRectangle(background, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (diagram is null)
        {
            Text(context, new("生成电路图后查看逻辑与信号连线", 28, 38, 16, Width: 520), palette.Text);
            return;
        }

        var activeNets = traceNets ?? (selection switch
        {
            HdlDiagramWire wire => new HashSet<string>(StringComparer.Ordinal) { wire.Net },
            HdlDiagramNode node => diagram.Wires.Where(wire => wire.SourceNode == node.Id || wire.TargetNode == node.Id)
                .Select(wire => wire.Net).ToHashSet(StringComparer.Ordinal),
            _ => []
        });
        // 大图只为视口内的对象创建几何和文字。总览保留实际连线路径，放大后再绘制细节。
        var area = viewport.IsEmpty ? new Rect(RenderSize) : viewport;
        area.Inflate(90, 45);
        if (zoom < .14)
        {
            DrawOverview(context, area, palette, accent, activeNets);
            return;
        }
        var busPen = new Pen(palette.Bus, Math.Max(2.4, .42 / zoom));
        var wirePen = new Pen(palette.Wire, Math.Max(1.25, .32 / zoom));
        var activePen = new Pen(accent, Math.Max(3, 1.6 / zoom));
        var outline = new Pen(palette.Outline, Math.Max(1.45, .8 / zoom));
        var junctionPen = new Pen(background, .7);
        for (var pass = 0; pass <= (activeNets.Count == 0 ? 0 : 1); pass++)
        {
            foreach (var wire in diagram.Wires)
            {
                if (activeNets.Contains(wire.Net) != (pass == 1))
                {
                    continue;
                }
                var pen = pass == 1 ? activePen : wire.BitMappings.Length > 1 ? busPen : wirePen;
                for (var i = 1; i < wire.Points.Length; i++)
                {
                    var first = Point(wire.Points[i - 1]);
                    var last = Point(wire.Points[i]);
                    if (!area.IntersectsWith(new Rect(first, last)))
                    {
                        continue;
                    }
                    if (!traces.TryGetValue(wire, out var geometry))
                    {
                        traces.Add(wire, geometry = Trace(wire));
                    }
                    context.DrawGeometry(null, pen, geometry);
                    break;
                }
            }
        }
        foreach (var junction in diagram.Junctions)
        {
            if (!area.Contains(Point(junction.Position)))
            {
                continue;
            }
            var brush = activeNets.Contains(junction.Net) ? accent : junction.Width > 1 ? palette.Bus : palette.Wire;
            var radius = junction.Width > 1 ? 3.5 : 2.8;
            context.DrawEllipse(brush, junctionPen, Point(junction.Position), radius, radius);
        }
        foreach (var node in diagram.Nodes)
        {
            var rect = new Rect(node.X, node.Y, node.Width, node.Height);
            if (!area.IntersectsWith(rect))
            {
                continue;
            }
            var pen = Equals(node, selection) ? activePen : outline;
            if (!glyphs.TryGetValue(node, out var glyph))
            {
                var drawing = HdlSchematicGlyph.Create(node);
                glyph = (drawing.Paths.Select(path => (FrozenPath(path.Data), path.Filled)).ToArray(), drawing.Labels);
                glyphs.Add(node, glyph);
            }
            context.PushTransform(new TranslateTransform(node.X, node.Y));
            foreach (var (geometry, filled) in glyph.Shapes)

            {
                context.DrawGeometry(filled ? palette.Body : null, pen, geometry);
            }
            foreach (var label in glyph.Labels)

            {
                if (area.Contains(node.X + label.X, node.Y + label.Y))
                {
                    Text(context, label, palette.Text);
                }
            }
            context.Pop();
        }
        foreach (var wire in diagram.Wires)
        {
            if (wire.LabelPosition is not { } point || !area.Contains(Point(point)))
            {
                continue;
            }
            var selected = activeNets.Contains(wire.Net);
            var tag = new HdlSchematicGlyph.Label(wire.Label, point.X, point.Y, 11, "middle", 138);
            Text(context, tag, selected ? accent : palette.Text, background);
        }
        if (traceEndpoint is { } endpoint)

        {
            context.DrawEllipse(background, new Pen(accent, 2), Point(endpoint), 4, 4);
        }
    }

    private void DrawOverview(DrawingContext context, Rect area, Palette palette, Brush accent, IReadOnlySet<string> active)
    {
        // 数千个平行分支在总览里落到相同像素。只合成当前视口，避免 WPF 为每条长线执行抗锯齿。
        area.Intersect(new Rect(RenderSize));
        if (diagram is null || area.IsEmpty || area.Width <= 0 || area.Height <= 0)
        {
            return;
        }
        var scale = Math.Min(zoom, 4096 / Math.Max(area.Width, area.Height));
        var width = Math.Max(1, (int)Math.Ceiling(area.Width * scale));
        var height = Math.Max(1, (int)Math.Ceiling(area.Height * scale));
        var pixels = new uint[width * height];
        var wireColor = Pixel(palette.Wire, 120);
        var busColor = Pixel(palette.Bus, 175);
        var highlight = Pixel(accent, 255);
        var body = Pixel(palette.Body, 255);
        var outline = Pixel(palette.Outline, 255);
        int X(double x) => (int)Math.Floor((x - area.Left) * scale);
        int Y(double y) => (int)Math.Floor((y - area.Top) * scale);

        for (var pass = 0; pass <= (active.Count > 0 ? 1 : 0); pass++)
        {
            foreach (var wire in diagram.Wires)
            {
                if (active.Contains(wire.Net) != (pass == 1))
                {
                    continue;
                }
                var color = pass == 1 ? highlight : wire.BitMappings.Length > 1 ? busColor : wireColor;
                for (var i = 1; i < wire.Points.Length; i++)
                {
                    var a = wire.Points[i - 1];
                    var b = wire.Points[i];
                    if (a.Y == b.Y)
                    {
                        var y = Y(a.Y);
                        var left = Math.Max(0, X(Math.Min(a.X, b.X)));
                        var right = Math.Min(width - 1, X(Math.Max(a.X, b.X)));
                        if ((uint)y < (uint)height && right >= left)

                        {
                            pixels.AsSpan(y * width + left, right - left + 1).Fill(color);
                        }
                    }
                    else
                    {
                        var x = X(a.X);
                        if ((uint)x >= (uint)width)
                        {
                            continue;
                        }
                        var bottom = Math.Min(height - 1, Y(Math.Max(a.Y, b.Y)));
                        for (var y = Math.Max(0, Y(Math.Min(a.Y, b.Y))); y <= bottom; y++)

                        {
                            pixels[y * width + x] = color;
                        }
                    }
                }
            }
        }
        foreach (var node in diagram.Nodes)
        {
            var left = Math.Max(0, X(node.X));
            var right = Math.Min(width - 1, X(node.X + node.Width));
            if (left > right)
            {
                continue;
            }
            var top = Math.Max(0, Y(node.Y));
            var bottom = Math.Min(height - 1, Y(node.Y + node.Height));
            var color = ReferenceEquals(node, selection) ? highlight : outline;
            for (var y = top; y <= bottom; y++)
            {
                var row = pixels.AsSpan(y * width + left, right - left + 1);
                row.Fill(y == top || y == bottom ? color : body);
                row[0] = row[^1] = color;
            }
        }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        context.DrawImage(frame, new Rect(area.X, area.Y, width / scale, height / scale));

        static uint Pixel(Brush brush, int opacity)
        {
            var color = (brush as SolidColorBrush)?.Color ?? Colors.White;
            return (uint)(opacity << 24 | color.R << 16 | color.G << 8 | color.B);
        }
    }

    private object? Hit(Point point)
    {
        if (diagram is null)
        {
            return null;
        }
        var node = diagram.Nodes.FirstOrDefault(item => new Rect(item.X, item.Y, item.Width, item.Height).Contains(point));
        if (node is not null)
        {
            return node;
        }
        HdlDiagramWire? best = null;
        double distance = 5;
        foreach (var wire in diagram.Wires)
        {
            if (zoom >= .14 && wire.LabelPosition is { } label &&
                Math.Abs(point.Y - label.Y) <= 7 &&
                Math.Abs(point.X - label.X) <= Math.Clamp(wire.Label.Length * 3.5 + 4, 15, 69))

            {
                return wire;
            }
            for (int index = 1; index < wire.Points.Length; index++)
            {
                var first = wire.Points[index - 1];
                var next = wire.Points[index];
                double x = Math.Clamp(point.X, Math.Min(first.X, next.X), Math.Max(first.X, next.X));
                double y = Math.Clamp(point.Y, Math.Min(first.Y, next.Y), Math.Max(first.Y, next.Y));
                double offset = Math.Sqrt((x - point.X) * (x - point.X) + (y - point.Y) * (y - point.Y));
                if (offset >= distance)
                {
                    continue;
                }
                best = wire;
                distance = offset;
            }
        }
        return best;
    }

    private void Text(DrawingContext context, HdlSchematicGlyph.Label label, Brush brush, Brush? backdrop = null)
    {
        var formatted = new FormattedText(label.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), label.Size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = label.Width,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
        var width = formatted.WidthIncludingTrailingWhitespace;
        var x = label.X - (label.Anchor == "middle" ? width / 2 : label.Anchor == "end" ? width : 0);
        var y = label.Y - formatted.Height / 2;
        if (backdrop is not null)

        {
            context.DrawRoundedRectangle(backdrop, null, new Rect(x - 3, y, width + 6, formatted.Height), 2, 2);
        }
        context.DrawText(formatted, new Point(x, y));
    }

    private static Geometry Trace(HdlDiagramWire wire)
    {
        var geometry = new StreamGeometry();
        using (var drawing = geometry.Open())
        {
            foreach (var stroke in wire.Strokes.Length == 0 ? [wire.Points] : wire.Strokes)
            {
                drawing.BeginFigure(Point(stroke[0]), false, false);
                drawing.PolyLineTo(stroke.Skip(1).Select(Point).ToArray(), true, false);
            }
        }
        geometry.Freeze();
        return geometry;
    }

    private static Geometry FrozenPath(string data)
    {
        var path = Geometry.Parse(data);
        if (path.CanFreeze && !path.IsFrozen)
        {
            path.Freeze();
        }
        return path;
    }

    private static Point Point(HdlPoint point) => new(point.X, point.Y);
    private static Brush Brush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
