namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using StudioX.Application;

public partial class MainWindow
{
    private void MainMenu_Click(object sender, RoutedEventArgs e) => OpenMainMenu(Key.OemBackslash);

    private bool OpenMainMenu(Key key)
    {
        if (!MainCommandMenu.IsVisible)
        {
            return false;
        }
        MenuItem? group = null;
        if (key is not (Key.OemBackslash or Key.Oem5))
        {
            if (key is not (Key.F or Key.E or Key.V or Key.B or Key.D or Key.T or Key.H))
            {
                return false;
            }
            var mnemonic = $"(_{key})";
            group = MainMenuItems.Items.OfType<MenuItem>().FirstOrDefault(item =>
                item.Header is string title && title.EndsWith(mnemonic, StringComparison.OrdinalIgnoreCase));
            if (group is not { Visibility: Visibility.Visible, IsEnabled: true })
            {
                return false;
            }
        }

        // 与工程选择器共用弹出方式，菜单命令继续从原来聚焦的编辑器路由。
        MainMenuItems.PlacementTarget = MainCommandMenu;
        MainMenuItems.IsOpen = true;
        if (group is not null)
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (!MainMenuItems.IsOpen || !group.IsEnabled)
                {
                    return;
                }
                group.Focus();
                group.IsSubmenuOpen = true;
            }, System.Windows.Threading.DispatcherPriority.Input);
        }
        return true;
    }

    private void ProjectSwitcher_Click(object sender, RoutedEventArgs e) => OpenSwitcher((Button)sender, CreateProjectMenu());
    private void GitSwitcher_Click(object sender, RoutedEventArgs e) => OpenSwitcher((Button)sender, CreateGitMenu());
    private void TargetSwitcher_Click(object sender, RoutedEventArgs e) => OpenSwitcher((Button)sender, CreateTargetMenu());

    private static void OpenSwitcher(Button anchor, ContextMenu menu)
    {
        menu.PlacementTarget = anchor;
        anchor.ContextMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (anchor.ContextMenu == menu)
            {
                anchor.ClearValue(ContextMenuProperty);
            }
        };
        menu.IsOpen = true;
    }

    private static ContextMenu CreateSwitcherMenu()
    {
        var menu = new ContextMenu { Placement = PlacementMode.Bottom, VerticalOffset = 4 };
        SetMenuColors(menu);
        return menu;
    }

    private MenuItem SwitcherAction(object header, RoutedEventHandler action, Control? source = null, string shortcut = "")
    {
        bool Available() => !closing && !projectActionsBusy && pendingOperation.IsCompleted && source?.IsEnabled != false;
        var item = new MenuItem { Header = header, IsEnabled = Available(), InputGestureText = shortcut, ToolTip = source?.ToolTip };
        ToolTipService.SetShowOnDisabled(item, true);
        item.Click += (sender, args) =>
        {
            if (Available())
            {
                action(sender, args);
            }
        };
        return item;
    }

    private static MenuItem SwitcherCaption(string text)
    {
        var label = new TextBlock { Text = text, MaxWidth = 380, TextWrapping = TextWrapping.Wrap };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return new MenuItem { Header = label, IsHitTestVisible = false, Focusable = false };
    }

    private ContextMenu CreateProjectMenu()
    {
        var menu = CreateSwitcherMenu();
        menu.Items.Add(SwitcherAction("新建工程…", NewProject_Click, shortcut: "Ctrl+N"));
        menu.Items.Add(SwitcherAction("打开工程…", OpenProject_Click, shortcut: "Ctrl+O"));
        menu.Items.Add(new Separator());
        menu.Items.Add(SwitcherCaption(RecentProjects.Items.Count == 0 ? "暂无最近工程" : "最近工程"));
        // 复用欢迎页快照。打开菜单不探测磁盘，选择时沿用缺失工程检查和未保存文档处理。
        foreach (var recent in RecentProjects.Items.OfType<RecentProject>())
        {
            // MenuItem 对字符串识别助记键，工程名中的下划线应原样显示。
            var label = new TextBlock { Text = recent.Name, MaxWidth = 380, TextTrimming = TextTrimming.CharacterEllipsis };
            var item = SwitcherAction(label, RecentProject_Click);
            item.Tag = item.ToolTip = recent.Directory;
            item.IsChecked = string.Equals(projectDirectory, recent.Directory, StringComparison.OrdinalIgnoreCase);
            AutomationProperties.SetName(item, recent.Name);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(SwitcherAction("关闭工程", CloseProject_Click, CloseProjectMenu, "Ctrl+Shift+W"));
        return menu;
    }

    private ContextMenu CreateGitMenu()
    {
        var menu = CreateSwitcherMenu();
        menu.Items.Add(SwitcherAction("Git 图谱", GitGraph_Click));
        menu.Items.Add(SwitcherAction("快照与恢复", GitSnapshots_Click, GitSnapshotsMenu));
        menu.Items.Add(SwitcherAction("GitHub 协作", GitHubWorkspace_Click));
        return menu;
    }

    private ContextMenu CreateTargetMenu()
    {
        var menu = CreateSwitcherMenu();
        menu.Items.Add(SwitcherCaption(projectDirectory is null ? BuildConfiguration.Text : $"{WindowProjectTitle.Text} · {BuildConfiguration.Text}"));
        menu.Items.Add(new Separator());
        menu.Items.Add(SwitcherAction("器件与模板", DevicesAndTemplates_Click));
        if (supportsDownload)

        {
            menu.Items.Add(SwitcherAction("下载设置", DownloadSettings_Click, DownloadSettingsButton));
        }
        if (OpenConfigurationButton.Visibility == Visibility.Visible)

        {
            menu.Items.Add(SwitcherAction($"打开 {ConfigurationCaption.Text}", OpenConfiguration_Click, OpenConfigurationButton));
        }
        return menu;
    }
}
