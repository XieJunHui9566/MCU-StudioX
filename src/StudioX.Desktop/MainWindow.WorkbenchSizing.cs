namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;

public partial class MainWindow
{
    private void InitializeWorkbenchSizing()
    {
        WelcomeColumns.SizeChanged += (_, _) => FitWelcomeColumns();
        TitleBar.SizeChanged += (_, _) => FitToolbar();
        WindowCommands.SizeChanged += (_, _) => FitToolbar();
        ProjectCommands.SizeChanged += (_, _) => FitToolbar();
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
        BottomTabs.SelectionChanged += (_, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, BottomTabs))
            {
                FitWorkbenchPanes();
            }
        };
        BottomTabs.SizeChanged += (_, args) =>
        {
            if (!args.WidthChanged)
            {
                return;
            }
            // 窄栏优先收紧页签留白。调试页或较长的问题计数仍可按实际内容换行。
            var padding = BottomTabs.ActualWidth < 520 ? new Thickness(4, 3, 4, 3) : new Thickness(11, 4, 11, 4);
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

    private void ProjectForm_SizeChanged(object sender, SizeChangedEventArgs e) => FitProjectForms();

    private void FitProjectForms()
    {
        // 按文档实际可用宽度排布，兼顾分栏和两侧工具窗口。宽屏沿用原来的卡片尺寸。
        var width = PackagesBody.ActualWidth;
        if (width > 0)
        {
            var form = Math.Min(580, width);
            NewProjectPanel.Width = form;
            var stacked = form < 260 + FontSize * 12;
            VendorField.Width = stacked ? form : Math.Max(200, FontSize * 10);
            VendorField.Margin = stacked ? new Thickness() : new Thickness(0, 0, 16, 0);
            PackField.Width = stacked ? form : form - VendorField.Width - 16;
            DeviceOverview.Width = form;
            DeviceOverview.Margin = new(0, 0, width >= 600 ? 20 : 0, 20);
            ProjectSettingsCards.Width = Math.Min(420, width);
            var compactFields = ProjectSettingsCards.Width < Math.Max(380, FontSize * 26);
            FlashFields.Columns = compactFields ? 1 : 3;
            PsramFields.Columns = compactFields ? 1 : 2;
        }

        if (StcPage.ActualWidth <= 0)
        {
            return;
        }
        // 下载配置的保存入口固定在表单外。短窗口收紧导航文案，长诊断可单独滚动。
        var compact = StcPage.ActualWidth < 200 + FontSize * 19;
        var shortPage = StcPage.ActualHeight < 360;
        StcPageHeader.Margin = compact || shortPage ? new(8, 2, 8, 2) : new(24, 16, 24, 8);
        StcPageTitle.Visibility = shortPage ? Visibility.Collapsed : Visibility.Visible;
        StcDownloadTarget.Margin = shortPage ? new Thickness() : new(0, 6, 0, 8);
        StcStatusScroll.MaxHeight = Math.Ceiling(FontSize * (shortPage ? 1.55 : 3.2));
        foreach (Button action in StcPageActions.Children)
        {
            action.Content = compact ? action.Tag switch
            {
                "connection" => "连接",
                "hardware" => "硬件",
                "debug" => "调试",
                _ => "保存"
            } : action.ToolTip;
            if (compact)
            {
                action.Padding = new(5, 3, 5, 3);
            }
            else
            {
                action.ClearValue(PaddingProperty);
            }
        }
    }

    private void FitWelcomeColumns()
    {
        var stack = WelcomeColumns.ActualWidth < Math.Max(500, FontSize * 30);
        if (Grid.GetRow(WelcomeTools) == (stack ? 1 : 0))
        {
            return;
        }
        Grid.SetColumnSpan(WelcomeHistory, stack ? 3 : 1);
        Grid.SetRow(WelcomeTools, stack ? 1 : 0);
        Grid.SetColumn(WelcomeTools, stack ? 0 : 2);
        Grid.SetColumnSpan(WelcomeTools, stack ? 3 : 1);
        WelcomeTools.Margin = new Thickness(0, stack ? 20 : 0, 0, 0);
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
        // 只折叠短标题，保留图标、提示、可访问名称和用户设定的面板宽度。
        var captions = WorkbenchBody.ActualWidth >= 1120 && WorkbenchBody.ActualHeight >= 565 && FontSize <= 17;
        var railWidth = captions ? 58 : 48;
        if (ToolRail.GetShowLabels(NavigationRail) != captions)
        {
            ToolRail.SetShowLabels(NavigationRail, captions);
            ToolRail.SetShowLabels(UtilityRail, captions);
            columns[0].Width = columns[^1].Width = new GridLength(railWidth);
        }
        var free = WorkbenchBody.ActualWidth - 2 * railWidth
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
        // 页签和侧栏入口共用临时高度，切离终端后恢复用户拖动的输出区高度。
        if (BottomTabs.SelectedItem == ProjectTerminalTab)
        {
            minimumOutput = Math.Max(310, (header?.ActualHeight ?? 34) + FontSize * 5 + 80);
            reserve = Math.Clamp(height - minimumOutput - BottomDividerRow.Height.Value, 200, reserve);
        }
        if (stackedEditors)
        {
            reserve = Math.Max(reserve, Math.Min(460, height - minimumOutput - BottomDividerRow.Height.Value));
        }
        BottomRow.MaxHeight = Math.Max(100, height - reserve - BottomDividerRow.Height.Value);
        BottomRow.MinHeight = bottom ? Math.Min(BottomRow.MaxHeight, minimumOutput) : 0;
    }

    // 先收紧可变字段，仍放不下时让构建组整体移到下一行。按子项原始宽度判断，
    // 避免使用 Grid 裁切后的 ActualWidth 导致在单双行之间反复跳动。
    private void FitToolbar()
    {
        var width = TitleBar.ActualWidth;
        if (width <= 0)
        {
            return;
        }
        var large = FontSize >= 19;
        StudioBrand.Visibility = width >= 1260 && !large ? Visibility.Visible : Visibility.Collapsed;
        HeaderDevice.Visibility = !large && !string.IsNullOrWhiteSpace(HeaderDevice.Text) ? Visibility.Visible : Visibility.Collapsed;
        var compact = width < 1270 || large;
        WindowProjectTitle.MaxWidth = compact ? 134 : 192;
        ConfigurationCaption.Visibility = width >= 1540 && !large ? Visibility.Visible : Visibility.Collapsed;
        var bindingHint = downloadConfiguration?.NeedsBoardBinding == true;
        var tight = width < 1120 && large && (bindingHint || VerilogSynthesisButton.Visibility == Visibility.Visible);
        BuildTargetBadge.MaxWidth = tight ? 130 : compact ? 163 : 218;
        DownloadProbePicker.MinWidth = tight ? 108 : compact ? 138 : 164;
        DownloadProbePicker.MaxWidth = tight ? 120 : compact ? 172 : 208;
        FindText.Width = Math.Clamp(width - FontSize * 28 - 180, 150, 300);
        // 省略常规的“烧录器”字段名时仍要保留未绑定和不支持下载的诊断。
        ProbeCaptionSlot.Visibility = width < 1520 && DownloadProbePicker.Visibility == Visibility.Visible &&
            !bindingHint ? Visibility.Collapsed : Visibility.Visible;
        var actions = MainToolbar.Children.Cast<UIElement>().Sum(item => item.DesiredSize.Width);
        var project = ProjectCommands.Children.Cast<UIElement>().Sum(item => item.DesiredSize.Width);
        var separate = actions + project + WindowCommands.DesiredSize.Width + 58 > width;
        if (Grid.GetRow(MainToolbar) != (separate ? 1 : 0))
        {
            Grid.SetRow(MainToolbar, separate ? 1 : 0);
            Grid.SetColumn(MainToolbar, separate ? 0 : 1);
            Grid.SetColumnSpan(MainToolbar, separate ? 3 : 1);
            Grid.SetColumnSpan(ProjectCommands, separate ? 2 : 1);
            MainToolbar.Margin = new Thickness(0, 0, 0, separate ? 7 : 0);
        }
        FitEditorActions();
    }

    private void OutputRail_Click(object sender, RoutedEventArgs e)
    {
        var tab = sender == BuildRailButton ? 0 : sender == DeviceRailButton ? 1 : sender == TerminalRailButton ? 3 : 4;
        if (BottomPanel.IsVisible && BottomTabs.SelectedIndex == tab)

        {
            ToggleBottom_Click(sender, e);
        }
        else if (tab == 3)

        {
            ProjectTerminal_Click(sender, e);
        }
        else

        {
            ShowBottom(tab);
        }
    }

    private void MoreTools_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var menu = button.ContextMenu;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Right;
        menu.IsOpen = true;
    }

    private void FitEditorActions()
    {
        UndoCaption.Visibility = RedoCaption.Visibility = EditorSurface.ActualWidth < 330 + typographySettings.FontSize * 14
            ? Visibility.Collapsed : Visibility.Visible;
        // 双侧栏和大字号同时使用时，仍给文件路径留出可读空间。
        var shortLabels = EditorSurface.ActualWidth < 180 + 12 * typographySettings.FontSize;
        OutlineToggle.Content = shortLabels ? "结构" : "文件结构";
        BuildAssemblyButton.Content = shortLabels ? "汇编" : "查看汇编";
        FitMarkdownActions();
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
