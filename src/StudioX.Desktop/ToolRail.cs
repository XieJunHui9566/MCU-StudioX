namespace StudioX.Desktop;

using System.Windows;

// 工具按钮的短标题与完整无障碍名称分开，插件按钮也沿用同一模板。
public static class ToolRail
{
    public static readonly DependencyProperty CaptionProperty = DependencyProperty.RegisterAttached(
        "Caption", typeof(string), typeof(ToolRail), new PropertyMetadata(""));
    public static string GetCaption(DependencyObject target) => (string)target.GetValue(CaptionProperty);
    public static void SetCaption(DependencyObject target, string value) => target.SetValue(CaptionProperty, value);

    public static readonly DependencyProperty EdgeProperty = DependencyProperty.RegisterAttached(
        "Edge", typeof(HorizontalAlignment), typeof(ToolRail), new PropertyMetadata(HorizontalAlignment.Left));
    public static HorizontalAlignment GetEdge(DependencyObject target) => (HorizontalAlignment)target.GetValue(EdgeProperty);
    public static void SetEdge(DependencyObject target, HorizontalAlignment value) => target.SetValue(EdgeProperty, value);

    public static readonly DependencyProperty ShowLabelsProperty = DependencyProperty.RegisterAttached(
        "ShowLabels", typeof(bool), typeof(ToolRail), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetShowLabels(DependencyObject target) => (bool)target.GetValue(ShowLabelsProperty);
    public static void SetShowLabels(DependencyObject target, bool value) => target.SetValue(ShowLabelsProperty, value);
}
