namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using StudioX.Extensions.Abstractions;

internal sealed partial class PluginPanelRenderer
{
    private StackPanel BuildPanel(PluginPanelDefinition panel)
    {
        var body = new StackPanel();
        var title = Text(panel.Title, heading: true);
        title.SetResourceReference(TextBlock.FontSizeProperty, "WorkbenchHeadingSize");
        title.Margin = new Thickness(0, 0, 0, 6);
        var banner = new Border { Child = title, BorderThickness = new Thickness(0, 0, 0, 1), Margin = new Thickness(0, 0, 0, 5) };
        banner.SetResourceReference(Border.BorderBrushProperty, "Border");
        body.Children.Add(banner);

        var widgets = panel.Widgets;
        int start = Array.FindIndex(widgets, widget => widget.Kind == "form");
        // 仅将“说明、单个输入表单、结果”分栏。保留其它插件声明的顺序和键盘遍历顺序。
        bool split = start >= 0 && start + 1 < widgets.Length &&
            widgets.Take(start).All(item => item.Kind == "text") &&
            widgets.Skip(start + 1).All(item => item.Kind is "table" or "plot" or "chart" or "metric" or "text" or "input" or "projectLink");
        var target = body;
        foreach (var (index, widget) in widgets.Index())
        {
            var view = RenderWidget(widget, 0);
            if (split && index == start)
            {
                target = new StackPanel();
                body.Children.Add(ArrangeFields(view, target));
            }
            else
            {
                target.Children.Add(view);
            }
        }
        return body;
    }

    private static Grid ArrangeFields(FrameworkElement input, StackPanel output)
    {
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        var settings = new ColumnDefinition();
        grid.ColumnDefinitions.Add(settings);
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var results = new Border { Child = output };
        results.SetResourceReference(Border.BorderBrushProperty, "Border");
        grid.Children.Add(input);
        grid.Children.Add(results);
        bool? sideBySide = null;
        void Arrange()
        {
            bool wide = grid.ActualWidth >= Math.Max(710, TextElement.GetFontSize(grid) * 52);
            if (sideBySide == wide)
            {
                return;
            }
            sideBySide = wide;
            settings.Width = wide ? new GridLength(.66, GridUnitType.Star) : new GridLength(0);
            Grid.SetColumn(input, wide ? 0 : 1);
            Grid.SetColumn(results, 1);
            Grid.SetRow(results, wide ? 0 : 1);
            input.Margin = wide ? new Thickness(0, 0, 18, 0) : new Thickness(0, 0, 0, 14);
            results.Padding = wide ? new Thickness(18, 0, 0, 0) : new Thickness(0, 10, 0, 0);
            results.BorderThickness = wide ? new Thickness(1, 0, 0, 0) : new Thickness(0, 1, 0, 0);
        }
        Arrange();
        grid.SizeChanged += (_, _) => Arrange();
        return grid;
    }

    private static TextBlock Heading(string label)
    {
        var heading = Text(label, true);
        heading.Margin = new Thickness(0, 10, 0, 4);
        return heading;
    }

    private static FrameworkElement ValueDisplay(PluginPanelWidget widget)
    {
        var label = widget.Label.Trim();
        var value = ValueText(widget.Value);
        if (PluginPixelPreview.TryCreate(value) is { } pixels)
        {
            var body = new StackPanel();
            body.Children.Add(Heading(label));
            body.Children.Add(pixels);
            return body;
        }
        if (label.Length == 0 || value.Length == 0)
        {
            var single = Text(label.Length == 0 ? value : label, widget.Kind == "metric");
            if (label.Length == 0)
            {
                single.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            }
            return single;
        }
        // 标题和正文使用独立文本，便于辅助功能读取。较长的诊断正文可占用整行。
        var section = new StackPanel { Margin = new Thickness(0, 6, 0, 3) };
        section.Children.Add(Text(label, true));
        var detail = Text(value);
        if (widget.Kind == "metric")
        {
            detail.SetResourceReference(TextBlock.FontSizeProperty, "WorkbenchHeadingSize");
        }
        section.Children.Add(detail);
        return section;
    }

    private void DecorateMultiline(StackPanel group, TextBox input)
    {
        // 多行控件仍按插件的原始输入契约提交，复制时读取完整缓冲区，不改变选区。
        input.FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI");
        var copy = new Button { Content = "复制", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(8, 0, 0, 0) };
        var caption = (TextBlock)group.Children[0];
        copy.SetResourceReference(FrameworkElement.StyleProperty, "LabeledToolButton");
        System.Windows.Automation.AutomationProperties.SetName(copy, "复制 " + caption.Text);
        var header = new DockPanel();
        DockPanel.SetDock(copy, Dock.Right);
        header.Children.Add(copy);
        group.Children.Remove(caption);
        header.Children.Add(caption);
        group.Children.Insert(0, header);
        copy.Click += async (_, _) =>
        {
            try
            {
                Clipboard.SetText(input.Text);
                copy.Content = "已复制";
            }
            catch (System.Runtime.InteropServices.ExternalException error)
            {
                copy.Content = "复制失败";
                diagnostic(error.ToString());
            }
            await Task.Delay(1500);
            copy.Content = "复制";
        };
    }

    // 内层表格或多行文本已经到底时，继续滚动插件页，避免鼠标被困在子控件中。
    private static void RelayScrollAtBoundary(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || e.Handled)
        {
            return;
        }
        ScrollViewer? first = null;
        for (DependencyObject? item = e.OriginalSource as DependencyObject; item is Visual; item = VisualTreeHelper.GetParent(item))
        {
            if (item is not ScrollViewer scroll)
            {
                continue;
            }
            if (scroll.ScrollableHeight <= 0 || (e.Delta < 0 ? scroll.VerticalOffset >= scroll.ScrollableHeight : scroll.VerticalOffset <= 0))
            {
                first ??= scroll;
                continue;
            }
            if (first is null)
            {
                return;
            }
            if (e.Delta < 0)
            {
                scroll.LineDown();
            }
            else
            {
                scroll.LineUp();
            }
            e.Handled = true;
            return;
        }
    }
}
