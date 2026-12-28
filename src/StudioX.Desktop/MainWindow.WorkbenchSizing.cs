namespace StudioX.Desktop;

using System.Windows;

public partial class MainWindow
{
    private void InitializeWorkbenchSizing()
    {
        WorkbenchBody.SizeChanged += (_, _) => FitWorkbenchPanes();
        AiSidebar.SizeChanged += (_, args) =>
        {
            if (args.WidthChanged)
            {
                FitWorkbenchPanes();
            }
        };
        AiSidebar.IsVisibleChanged += (_, _) => FitWorkbenchPanes();
        ProjectPanel.IsVisibleChanged += (_, _) => FitWorkbenchPanes();
        BottomPanel.IsVisibleChanged += (_, _) => FitWorkbenchPanes();
        BottomTabs.SizeChanged += (_, args) =>
        {
            if (!args.WidthChanged)
            {
                return;
            }
            // 窄栏优先收紧页签留白。调试页或较长的问题计数仍可按实际内容换行。
            var padding = BottomTabs.ActualWidth < 520 ? new Thickness(6, 5, 6, 5) : new Thickness(16, 8, 16, 8);
            foreach (System.Windows.Controls.TabItem tab in BottomTabs.Items)
            {
                if (tab.Padding != padding)
                {
                    tab.Padding = padding;
                }
            }
        };
        BottomTabs.Loaded += (_, _) =>
        {
            if (BottomTabs.Template.FindName("HeaderPanel", BottomTabs) is FrameworkElement tabs)
            {
                tabs.SizeChanged -= BottomHeadersChanged;
                tabs.SizeChanged += BottomHeadersChanged;
                FitWorkbenchPanes();
            }
        };
        MainToolbar.SizeChanged += (_, _) => FitToolbar();
        EditorSurface.SizeChanged += (_, args) =>
        {
            if (args.HeightChanged)
            {
                FitEditorHeight();
            }
        };
        EditorSurface.IsVisibleChanged += (_, _) => FitEditorHeight();
    }

    private void BottomHeadersChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.HeightChanged)
        {
            FitWorkbenchPanes();
        }
    }

    // 只约束本次安排的实际尺寸。Width/Height 始终保留拖动值，跨屏或关闭侧栏后即可恢复。
    private void FitWorkbenchPanes()
    {
        if (WorkbenchBody.ActualWidth <= 0 || WorkbenchBody.ActualHeight <= 0)
        {
            return;
        }
        var tree = ProjectPanel.Visibility == Visibility.Visible;
        var assistant = AiSidebar.Visibility == Visibility.Visible;
        var columns = WorkbenchBody.ColumnDefinitions;
        var free = WorkbenchBody.ActualWidth - columns[0].ActualWidth - columns[^1].ActualWidth
            - ProjectSplitterColumn.Width.Value - AiSidebarSplitterColumn.Width.Value;
        var treeMin = tree ? Math.Max(180, FontSize * 9) : 0d;
        var assistantMin = assistant ? 320d : 0d;
        var split = secondaryTabs?.Visibility == Visibility.Visible;
        var editor = Math.Min(split ? SideBySideWidth : Math.Max(EditorGroupMinimumWidth, FontSize * 16), free - treeMin - assistantMin);
        var budget = Math.Floor(free - editor);
        AiSidebarColumn.MinWidth = assistantMin;
        AiSidebarColumn.MaxWidth = Math.Clamp(budget - treeMin, 320, 620);
        ProjectColumn.MinWidth = treeMin;
        var assistantWidth = assistant ? Math.Clamp(AiSidebarColumn.Width.Value, assistantMin, AiSidebarColumn.MaxWidth) : 0;
        ProjectColumn.MaxWidth = Math.Clamp(budget - assistantWidth, 180, 600);

        var bottom = BottomPanel.Visibility == Visibility.Visible;
        BottomDividerRow.Height = new(bottom ? 4 : 0);
        var height = WorkbenchBody.ActualHeight;
        ProjectDetails.MaxHeight = Math.Max(90, Math.Floor(height * .55));
        var reserve = Math.Clamp(Math.Ceiling(height * .5), 210, 320);
        // 页签换行后，输出区仍需露出日志正文，不能只留下标签条。
        var header = BottomTabs.Template?.FindName("HeaderPanel", BottomTabs) as FrameworkElement;
        var minimumOutput = Math.Max(90, (header?.ActualHeight ?? 34) + FontSize * 2 + (stackedEditors ? 6 : 22));
        if (stackedEditors)
        {
            reserve = Math.Max(reserve, Math.Min(460, height - minimumOutput - BottomDividerRow.Height.Value));
        }
        BottomRow.MaxHeight = Math.Max(100, height - reserve - BottomDividerRow.Height.Value);
        BottomRow.MinHeight = bottom ? Math.Min(BottomRow.MaxHeight, minimumOutput) : 0;
    }

    // 宽度紧张时先收起文件操作和外观的文字，执行、下载、调试及停止始终保留标签。
    private void FitToolbar()
    {
        var width = MainToolbar.ActualWidth;
        if (width <= 0)
        {
            return;
        }
        var cube = OpenCubeMxButton.Visibility == Visibility.Visible;
        var compact = width < 780 + typographySettings.FontSize * 23 + (cube ? 42 + typographySettings.FontSize * 4 : 0);
        var captions = compact ? Visibility.Collapsed : Visibility.Visible;
        NewCaption.Visibility = OpenCaption.Visibility = SaveCaption.Visibility = AppearanceCaption.Visibility = captions;
        CubeMxCaption.Visibility = width < 820 + typographySettings.FontSize * 12 ? Visibility.Collapsed : Visibility.Visible;
        BuildTargetBadge.MaxWidth = compact ? 150 : 200;
        DownloadProbePicker.MinWidth = compact ? 135 : 210;
        DownloadProbePicker.MaxWidth = compact ? Math.Clamp(width - 800, 180, 300) : 340;
        FindText.Width = Math.Clamp(width - FontSize * 28 - 180, 150, 300);
        // 无匹配配置时此处是诊断，不能跟随普通字段标签一起隐藏。
        ProbeCaptionSlot.Visibility = compact && DownloadProbePicker.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
        FitEditorActions();
    }

    private void FitEditorActions()
    {
        UndoCaption.Visibility = RedoCaption.Visibility = EditorSurface.ActualWidth < 330 + typographySettings.FontSize * 14
            ? Visibility.Collapsed : Visibility.Visible;
    }

    // 小高度下保留源码正文，行列位置临时移到全局状态栏，语言和编码已在该栏显示。
    private void FitEditorHeight()
    {
        var compact = EditorSurface.ActualHeight < 160;
        EditorFooter.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactPosition.Visibility = compact && EditorSurface.IsVisible ? Visibility.Visible : Visibility.Collapsed;
        SourceEditor.Padding = compact ? new(8, 2, 8, 2) : new(12, 14, 12, 14);
        mirrorEditor.Padding = stackedEditors ? new(8, 2, 8, 2) : new(12);
    }
}
