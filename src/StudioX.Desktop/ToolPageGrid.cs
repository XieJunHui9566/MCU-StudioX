namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;

/// <summary>工具页面按可见高度分配星号行，表头换行后仍保留列表和详情的最小空间。</summary>
public sealed class ToolPageGrid : Grid
{
    public static readonly DependencyProperty ViewportHeightProperty = DependencyProperty.Register(
        nameof(ViewportHeight), typeof(double), typeof(ToolPageGrid),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double ViewportHeight
    {
        get => (double)GetValue(ViewportHeightProperty);
        set => SetValue(ViewportHeightProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // ScrollViewer 传入的无限高度会让 DataGrid 展开全部行，失去虚拟化和独立滚动。
        var size = base.MeasureOverride(new Size(availableSize.Width, ViewportHeight));
        return new Size(size.Width, Math.Max(size.Height, ViewportHeight));
    }
}
