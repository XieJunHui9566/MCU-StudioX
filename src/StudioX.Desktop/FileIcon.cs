namespace StudioX.Desktop;

using System.Globalization;
using System.Windows;
using System.Windows.Media;

/// <summary>文件类型同时用颜色与字形区分，在窄目录树和编辑标签中保持可辨认。</summary>
public sealed class FileIcon : FrameworkElement
{
    // 每个 UI 线程仅按内置类型和明暗色存图。相同类型更换 DPI 时替换旧图，不保留工程路径或视图。
    [ThreadStatic]
    private static Dictionary<(string Label, string Color, bool Light), (double Dpi, DrawingGroup Drawing)>? drawings;
    private (string Label, string Color)? fileStyle;

    public string FileName { get; init; } = "";
    public bool IsDirectory
    {
        get; init;
    }
    public bool IsExpanded
    {
        get; set;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var (label, color) = IsDirectory ? (IsExpanded ? "opened" : "closed", "#E0B55E") : fileStyle ??= Describe();
        var light = System.Windows.Application.Current?.TryFindResource("Background") is SolidColorBrush background &&
            background.Color.R * .299 + background.Color.G * .587 + background.Color.B * .114 >= 140;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var cache = drawings ??= [];
        var key = (label, color, light);
        if (!cache.TryGetValue(key, out var entry) || entry.Dpi != dpi)
        {
            entry = (dpi, CreateDrawing(label, color, light, dpi));
            cache[key] = entry;
        }
        dc.PushTransform(new ScaleTransform(ActualWidth / 20, ActualHeight / 20));
        dc.DrawDrawing(entry.Drawing);
        dc.Pop();
    }

    private (string Label, string Color) Describe()
    {
        if (CodeLanguage.ForFile(FileName) == "CMake")
        {
            return ("cmake", "");
        }
        if (CodeLanguage.IsMarkdown(FileName))
        {
            return ("MD", "#64B9E8");
        }
        var extension = System.IO.Path.GetExtension(FileName).ToLowerInvariant();
        return extension switch
        {
            ".c" => ("C", "#5D9FFF"),
            ".h" => ("H", "#BB83F4"),
            ".cpp" or ".cc" or ".cxx" => ("C+", "#5D9FFF"),
            ".hpp" or ".hh" or ".hxx" => ("H+", "#BB83F4"),
            ".s" or ".asm" => ("S", "#F0B957"),
            ".ld" or ".lds" => ("LD", "#EB9852"),
            ".dts" or ".dtsi" or ".overlay" => ("DT", "#78C8B9"),
            ".v" or ".sv" => ("V", "#78C8B9"),
            ".ve" => ("VE", "#78C8B9"),
            StudioX.Engine.Ag32ConfigurationFile.Extension => ("AG", "#BE92EA"),
            ".py" or ".pyw" or ".pyi" => ("PY", "#E4B957"),
            ".json" => ("{}", "#E4B957"),
            ".xml" or ".svd" => ("<>", "#53C59A"),
            ".txt" => ("T", "#A5B5CB"),
            _ => ("·", "#A5B5CB")
        };
    }

    private static DrawingGroup CreateDrawing(string label, string color, bool light, double pixelsPerDip)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            Draw(dc, label, color, light, pixelsPerDip);
        }
        group.Freeze();
        return group;
    }

    private static void Draw(DrawingContext dc, string label, string color, bool light, double pixelsPerDip)
    {
        if (label is "opened" or "closed")
        {
            var brush = Brush(color);
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(42, brush.Color.R, brush.Color.G, brush.Color.B)), new Pen(brush, 1.2),
                Geometry.Parse(label == "opened" ? "M2,6 L2,4 L8,4 L10,6 L17,6 L17,8 M2,8 L19,8 L16,16 L2,16 Z" : "M2,6 L2,4 L8,4 L10,6 L18,6 L18,16 L2,16 Z"));
        }
        else if (label == "cmake")
        {
            dc.DrawGeometry(Brush("#5D9FFF"), null, Geometry.Parse("M10,2 L2,17 L10,12 Z"));
            dc.DrawGeometry(Brush("#4AC79B"), null, Geometry.Parse("M10,2 L18,17 L10,12 Z"));
            dc.DrawGeometry(Brush("#F16E75"), null, Geometry.Parse("M3,18 L10,13 L17,18 Z"));
        }
        else
        {
            var brush = Brush(color);
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(30, brush.Color.R, brush.Color.G, brush.Color.B)), new Pen(brush, 1),
                Geometry.Parse("M4,1.5 L12,1.5 L16,5.5 L16,18.5 L4,18.5 Z M12,1.5 L12,5.5 L16,5.5"));
            var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                label.Length > 1 ? 8 : 11, brush, pixelsPerDip);
            dc.DrawText(text, new Point((20 - text.Width) / 2, 4.5));
        }

        SolidColorBrush Brush(string hex)
        {
            var value = (Color)ColorConverter.ConvertFromString(hex);
            if (light)
            {
                value = Color.FromRgb((byte)(value.R * .67), (byte)(value.G * .67), (byte)(value.B * .67));
            }
            return new(value);
        }
    }
}
