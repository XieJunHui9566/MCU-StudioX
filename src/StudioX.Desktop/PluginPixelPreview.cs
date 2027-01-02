namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

/// <summary>按原始行列显示方块字符点阵，防止字体回退和自动换行改变点阵形状。</summary>
internal sealed class PluginPixelPreview : FrameworkElement
{
    private readonly string[] matrix;
    private static readonly DependencyProperty InkProperty = DependencyProperty.Register("Ink", typeof(Brush),
        typeof(PluginPixelPreview), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty PaperProperty = DependencyProperty.Register("Paper", typeof(Brush),
        typeof(PluginPixelPreview), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private PluginPixelPreview(string[] rows)
    {
        matrix = rows;
        Width = rows[0].Length * 18;
        Height = rows.Length * 18;
        SetResourceReference(InkProperty, "Accent");
        SetResourceReference(PaperProperty, "Panel");
    }

    internal static FrameworkElement? TryCreate(string value)
    {
        if (value.Length is 0 or > 4160 || value[0] is not ('⬛' or '⬜'))
        {
            return null;
        }
        var rows = value.ReplaceLineEndings("\n").Split('\n');
        if (rows.Length > 64 || rows[0].Length > 64 || rows.Any(row => row.Length != rows[0].Length ||
            row.Any(point => point is not ('⬛' or '⬜'))))
        {
            return null;
        }
        var preview = new Viewbox
        {
            Child = new PluginPixelPreview(rows),
            StretchDirection = StretchDirection.DownOnly,
            MaxHeight = 290,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 5, 0, 9)
        };
        AutomationProperties.SetName(preview, value);
        return preview;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var ink = (Brush)GetValue(InkProperty);
        var paper = (Brush)GetValue(PaperProperty);
        for (int y = 0; y < matrix.Length; y++)

        {
            for (int x = 0; x < matrix[y].Length; x++)

            {
                drawing.DrawRectangle(matrix[y][x] == '⬛' ? ink : paper, null, new Rect(x * 18, y * 18, 16, 16));
            }
        }
    }
}
