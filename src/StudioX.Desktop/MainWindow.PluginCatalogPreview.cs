namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Application.Plugins;
using StudioX.Extensions;

public partial class MainWindow
{
    // 只在隔离窗口投影内存清单。示例图案取自各自的活动入口，不安装、授权或启动插件。
    private static PluginCatalogEntry[] PreviewPluginCatalog()
    {
        static PluginCatalogEntry Entry(PluginManifest manifest, bool bundled, bool enabled)
        {
            manifest.Activity?.Validate();
            return new(manifest.Id, manifest, manifest.Id + "/plugin.json", bundled, enabled, true, null);
        }
        return [
            Entry(new(1, 2, "studiox.bit-lab", "1.0.4", "程序员助手", "StudioX.LabPlugins.dll", "StudioX.LabPlugins.BitLabPlugin",
                ["commands", "panels", "agentTools", "panelWindows", "programmerCalculator", "calculatorRealtime"], [],
                Description: "转换进制、编辑位域并生成 C 常量。支持 8 至 64 位整数、逐位翻转与字节序转换，可在独立窗口中实时计算。",
                Activity: new(Title: "程序员助手", Icon: new([[3,5,8,5,8,12,3,12,3,5], [13,5,16,3,16,12], [12,12,20,12],
                    [3,17,3,21], [9,17,13,17,13,21,9,21,9,17], [19,17,19,21]]))), false, true),
            Entry(new(1, 2, "studiox.protocol-lab", "1.0.0", "协议校验助手", "StudioX.LabPlugins.dll", "StudioX.LabPlugins.ProtocolLabPlugin",
                ["commands", "panels", "agentTools"], [], Description: "计算 CRC、校验和与字节分布。",
                Activity: new(Title: "协议校验助手", Icon: new([[5,3,17,3,20,6,20,21,5,21,5,3], [8,7,14,7], [8,11,12,11], [8,16,11,19,17,13]]))), false, false),
            Entry(new(1, 2, "studiox.pixel-lab", "1.0.0", "像素图案工坊", "StudioX.LabPlugins.dll", "StudioX.LabPlugins.PixelLabPlugin",
                ["commands", "panels", "agentTools"], [], Description: "生成 OLED 单色点阵，支持反色与翻转。",
                Activity: new(Title: "像素图案工坊", Icon: new([[3,3,9,3,9,9,3,9,3,3], [15,3,21,3,21,9,15,9,15,3],
                    [9,9,15,9,15,15,9,15,9,9], [3,15,9,15,9,21,3,21,3,15], [15,15,21,15,21,21,15,21,15,15]]))), false, false),
            Entry(new(1, 3, "studiox.appearance-studio", "1.1.0", "外观工作室", "StudioX.AppearancePlugin.dll",
                "StudioX.AppearancePlugin.AppearanceStudioPlugin", ["panels"], [], Description: "预览主题、调整字体和壁纸。",
                Activity: new(Title: "外观", Icon: new([[12,3,5,3,3,7,3,14,7,20,12,21,14,19,12,16,17,16,21,12,21,7,17,3,12,3],
                    [7,7,7,8], [12,6,12,7], [17,8,17,9], [6,12,6,13]]))) { Scope = "application" }, true, true),
            Entry(new(1, 2, "studiox.workspace-overview", "1.0.0", "工程与串口概览", "StudioX.SamplePlugin.dll",
                "StudioX.SamplePlugin.WorkspaceOverviewPlugin", ["commands", "panels", "agentTools"], [],
                HostTools: ["project_info", "serial_status", "serial_read"], Description: "查看当前工程与串口状态。"), true, false),
            Entry(new(1, 1, "studiox.sensor-csv", "0.1.0", "传感器 CSV 解码器", "StudioX.SampleDecoder.dll",
                "StudioX.SampleDecoder.SensorCsvDecoder", ["decode"], [], Description: "解析逗号分隔的传感器数据。"), true, false)
        ];
    }

    private async Task RenderPluginCatalogPreviewAsync(string directory, Action<bool, string> check)
    {
        async Task Settle()
        {
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ApplicationIdle);
            UpdateLayout();
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var originalTypography = typographySettings;
        var originalTheme = currentTheme;
        var entries = PreviewPluginCatalog();
        var list = PluginCatalog.CatalogList;
        var filter = PluginCatalog.CatalogFilter;
        await CloseWorkspaceTabAsync(ExtensionsTab);
        ShowDocument(WelcomeTab);
        ShowLeftPanel(search: false);
        ProjectColumn.Width = new(254);
        ShowLeftPanel(search: true);
        ProjectColumn.Width = new(308);
        ShowPluginCatalog();
        PluginManager.SetCatalog(entries);
        await Settle();
        check(PluginCatalog.IsVisible && !WorkspaceSearch.IsVisible && !LeftToolTabs.IsVisible && WelcomeTab.IsSelected &&
            list.Items.Count == entries.Length && list.Items.Groups?.Count == 2, "插件目录按来源分组，打开时保留中央标签");
        check(list.Items.Cast<PluginCatalogRow>().All(row => !row.IsRunning && !row.CanOpen && row.CanUninstall != row.Entry.IsBundled),
            "启用授权不等于运行，内置插件不可卸载");
        ProjectColumn.Width = new(344);
        Click(ExtensionsRailButton);
        check(ProjectPanel.Visibility == Visibility.Collapsed, "重按插件入口收起左栏");
        var command = workbenchCommands.Single(item => item.Title == "插件管理");
        check(command.Shortcut == "Ctrl+Shift+X" && command.Enabled(), "命令面板提供无需工程的插件管理快捷键");
        await command.Execute();
        await Settle();
        check(PluginCatalog.IsVisible && ProjectColumn.Width.Value == 344, "命令面板恢复插件侧栏宽度");
        filter.Text = "@builtin @disabled @cap:decode";
        check(list.Items.Count == 1 && ((PluginCatalogRow)list.Items[0]).Entry.Id == "studiox.sensor-csv", "来源、状态和能力组合筛选");
        filter.Text = "不存在的插件";
        await Settle();
        check(list.Items.Count == 0 && PluginCatalog.EmptyView.IsVisible && WelcomeTab.IsSelected, "无匹配时显示空状态且保留中央文档");
        Click(PluginCatalog.EmptyAction);
        check(filter.Text == "" && list.Items.Count == entries.Length, "空状态操作清空筛选");
        filter.Text = "实时计算 @enabled";
        check(list.Items.Count == 1 && WelcomeTab.IsSelected, "按中文能力和启用状态筛选");
        list.SelectedIndex = 0;
        await Settle();
        check(PluginDetailTab.IsSelected && PluginDetails.Selected?.Entry.Id == entries[0].Id, "选择插件打开指定详情");
        Click(PluginCatalog.ClearButton);
        PluginDetails.Pages.SelectedIndex = 1;
        await Settle();
        check(PluginDetails.CommandList.IsVisible && !PluginDescendants(PluginDetails.CommandList).OfType<Button>().Any(),
            "未运行的插件不提供可执行命令");
        PluginDetails.Pages.SelectedIndex = 2;
        await Settle();
        check(PluginDetails.Runtime.IsVisible && PluginDetails.Runtime.Text.Length != 0, "运行状态页显示当前会话信息");
        PluginDetails.Pages.SelectedIndex = 0;
        Click(PluginCatalog.ToolsButton);
        await Settle();
        check(ExtensionsTab.IsSelected && PluginManager.IsVisible && PluginCatalog.IsVisible, "目录可打开插件工具并保留列表");
        filter.Text = "@id:studiox.bit-lab";
        check(list.Items.Count == 1 && ExtensionsTab.IsSelected, "按 ID 搜索不抢占工具标签");
        Click(PluginCatalog.ClearButton);
        await CloseWorkspaceTabAsync(ExtensionsTab);
        await CloseWorkspaceTabAsync(PluginDetailTab);
        PluginCatalog.OpenSelected();
        await Settle();
        check(PluginDetailTab.IsSelected && PluginDetails.Selected?.Entry.Id == entries[0].Id, "关闭后可再次打开同一条目");
        ShowLeftPanel(search: false);
        check(!PluginCatalog.IsVisible && ProjectColumn.Width.Value == 254, "切回工程恢复工程宽度");
        ShowLeftPanel(search: true);
        check(ProjectColumn.Width.Value == 308, "切回查找恢复查找宽度");
        AiSidebarColumn.Width = new(410);
        AiSidebarSplitterColumn.Width = new(5);
        AiSidebar.Visibility = AiSidebarSplitter.Visibility = Visibility.Visible;
        ShowPluginCatalog();
        await Settle();
        check(ProjectColumn.Width.Value == 344 && AiSidebarColumn.Width.Value == 410 &&
            PluginDetails.ActualWidth > 250 && PluginDetailTab.IsSelected, "左右侧栏同时显示时保留可见详情与各自宽度");
        HideAiSidebar();
        Width = 1460;
        Height = 960;
        foreach (var (theme, name) in new[] { (ThemeService.Dark, "dark"), (ThemeService.Light, "light") })
        {
            ApplyTheme(theme);
            await Settle();
            check(PluginDetails.IsVisible && PluginCatalog.ToolsButton.IsVisible && list.ActualHeight > 200, name + " 插件列表和详情可见");
            Render(this, Path.Combine(directory, $"catalog-{name}.png"));
        }
        Width = 1000;
        Height = 690;
        ApplyTypography(originalTypography with
        {
            FontSize = 24
        });
        ApplyTheme(ThemeService.Dark with
        {
            Colors = new(ThemeService.Dark.Colors)
            {
                ["Accent"] = "#B8E986",
                ["OnAccent"] = "#163020"
            }
        });
        await Settle();
        bool Fits(FrameworkElement control)
        {
            var bounds = control.TransformToAncestor(PluginCatalog).TransformBounds(new Rect(control.RenderSize));
            return control.IsVisible && !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0 &&
                bounds.Left >= -1 && bounds.Top >= -1 && bounds.Right <= PluginCatalog.ActualWidth + 1 && bounds.Bottom <= PluginCatalog.ActualHeight + 1;
        }
        check(Fits(filter) && Fits(PluginCatalog.ImportButton) && Fits(PluginCatalog.FilterButton) && Fits(PluginCatalog.ToolsButton) &&
            list.ActualHeight > 120 && PluginDetails.ActualWidth > 250, "窄窗最大字号保留搜索、安装、筛选、列表、工具和详情");
        Render(this, Path.Combine(directory, "catalog-24.png"));
        PluginDetails.Info.BringIntoView();
        await Settle();
        var info = PluginDetails.Info;
        var infoBounds = info.TransformToAncestor(PluginDetails.Scroll).TransformBounds(new Rect(info.RenderSize));
        check(PluginDetails.Scroll.ScrollableHeight > 0 && infoBounds.Top < PluginDetails.Scroll.ActualHeight && infoBounds.Bottom > 0 &&
            infoBounds.Left >= -1 && infoBounds.Right <= PluginDetails.Scroll.ActualWidth + 1, "窄窗安装信息可滚动到达且无横向裁切");
        Render(this, Path.Combine(directory, "catalog-info-24.png"));
        ApplyTypography(originalTypography);
        ApplyTheme(originalTheme);
        Width = 1460;
        Height = 1080;
        await CloseWorkspaceTabAsync(PluginDetailTab);
        ShowLeftPanel(search: false);
        await Settle();
    }
}
