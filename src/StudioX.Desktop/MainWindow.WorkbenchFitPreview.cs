namespace StudioX.Desktop;

using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Application.CodeIntelligence;

public partial class MainWindow
{
    // 仅在隔离窗口内使用内存文档和模拟面板，不接触用户工程、模型和探针。
    internal async Task RenderWorkbenchFitAsync(string directory)
    {
        var report = new List<string>();
        var failures = new List<string>();
        void Check(bool ok, string message)
        {
            if (!ok)
            {
                failures.Add(message);
            }
        }
        async Task Settle()
        {
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ApplicationIdle);
            UpdateLayout();
        }
        WindowState = WindowState.Normal;
        Width = 1460;
        Height = 920;
        ApplyTheme(ThemeService.Dark);
        ProjectTree.Visibility = Visibility.Visible;
        EmptyProject.Visibility = Visibility.Collapsed;
        var folder = new TreeViewItem { Header = FileLabel("motor_control", true), IsExpanded = true };
        ProjectTree.Items.Add(folder);
        WindowProjectTitle.Text = "motor_control";
        var sourceFolder = new TreeViewItem { Header = FileLabel("src", true), IsExpanded = true };
        var selected = CreateProjectNode(new ProjectEntry("main.c", "src/main.c", false, false));
        sourceFolder.Items.Add(selected);
        sourceFolder.Items.Add(new TreeViewItem { Header = FileLabel("motor.c", false) });
        folder.Items.Add(sourceFolder);
        var includes = new TreeViewItem { Header = FileLabel("include", true), IsExpanded = true };
        includes.Items.Add(new TreeViewItem { Header = FileLabel("motor.h", false) });
        folder.Items.Add(includes);
        folder.Items.Add(new TreeViewItem { Header = FileLabel("CMakeLists.txt", false) });
        selected.IsSelected = true;
        var channels = new TreeViewItem { Header = FileLabel("channels", true) };
        folder.Items.Add(channels);
        for (int i = 0; i < 200; i++)
        {
            channels.Items.Add(new TreeViewItem { Header = FileLabel($"channel_{i:D3}.c", false) });
        }
        HeaderDevice.Text = "STM32F407ZGT6";
        DeviceLabel.Text = "器件 / " + HeaderDevice.Text;
        BuildConfiguration.Text = "Debug";
        updatingDownloadPicker = true;
        DownloadProbePicker.ItemsSource = new[] { new { Id = "cmsis-dap", DisplayName = "DAP-Link (CMSIS-DAP)" } };
        DownloadProbePicker.SelectedIndex = 0;
        updatingDownloadPicker = false;
        var sample = """
            #include "motor.h"
            #include <stdint.h>

            #define CHANNEL_COUNT  4
            #define MAX_DUTY       100

            static uint8_t duty[CHANNEL_COUNT] = { 25, 50, 75, 100 };

            static void update_channels(void)
            {
                for (uint8_t i = 0; i < CHANNEL_COUNT; ++i) {
                    duty[i] = (duty[i] + 1) % (MAX_DUTY + 1);
                    motor_set_duty(i, duty[i]);
                }
            }

            int main(void)
            {
                start_motor();

                while (1) {
                    if (motor_tick()) {
                        update_channels();
                    }
                }
            }
            """;
        ShowSource(new SourceDocument("src/main.c", sample.ReplaceLineEndings("\r\n"), Encoding.UTF8, "", false));
        var main = activeEditor!;
        ShowSource(new SourceDocument("include/motor.h", "#pragma once\n#include <stdint.h>\nvoid start_motor(void);\nint motor_tick(void);\nvoid motor_set_duty(uint8_t channel, uint8_t duty);\n", Encoding.UTF8, "", false));
        var header = activeEditor!;
        await Settle();
        ShowDocument(main.Tab);
        ShowDocument(header.Tab);
        await Settle();
        var start = GC.GetAllocatedBytesForCurrentThread();
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 30; ++i)
        {
            ShowDocument(i % 2 == 0 ? main.Tab : header.Tab);
        }
        clock.Stop();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        report.Add($"30 synchronous tab switches: {clock.Elapsed.TotalMilliseconds:F1} ms, UI thread allocations {allocated:N0} bytes");
        await Settle();
        Check(EditorLanguage.Text.Contains("LF", StringComparison.Ordinal) && !EditorLanguage.Text.Contains("CRLF", StringComparison.Ordinal), "LF header");
        ShowDocument(main.Tab);
        await Settle();
        Check(EditorLanguage.Text.Contains("CRLF", StringComparison.Ordinal), "CRLF source");
        bool SingleHeader() => Grid.GetRow(MainToolbar) == 0 && MainCommandMenu.ActualWidth > 0 &&
            ProjectCommands.TranslatePoint(new(ProjectCommands.ActualWidth, 0), TitleBar).X + 48 <= MainToolbar.TranslatePoint(new(), TitleBar).X &&
            MainToolbar.TranslatePoint(new(MainToolbar.ActualWidth, 0), TitleBar).X <= WindowCommands.TranslatePoint(new(), TitleBar).X;
        report.Add($"header: project {ProjectCommands.ActualWidth}, actions {MainToolbar.DesiredSize.Width}, controls {WindowCommands.DesiredSize.Width}, width {TitleBar.ActualWidth}");
        Check(SingleHeader(), "wide header lost the drag area or overlaps window controls");
        Check(main.Tab.Template.FindName("Indicator", main.Tab) is Border { Background: not null } &&
            ProjectRailButton.Background == FindResource("SelectionSurface") && ProjectRailButton.Foreground == FindResource("Text") &&
            ProjectRailButton.Template.FindName("RailLabel", ProjectRailButton) is TextBlock { IsVisible: true, Text: "工程" } &&
            ProjectRailButton.Template.FindName("Edge", ProjectRailButton) is Border { IsVisible: true, HorizontalAlignment: HorizontalAlignment.Left } &&
            NavigationRail.ActualWidth == UtilityRail.ActualWidth && NavigationRail.ActualWidth == 58 && HeaderDevice.IsVisible,
            "active file, project selection or paired tool stripes");
        Check(CreateProjectMenu().Items.OfType<MenuItem>().Any(item => item.InputGestureText == "Ctrl+O") &&
            CreateGitMenu().Items.Count >= 3 && CreateTargetMenu().Items.Count >= 3, "header switcher commands");
        Check(selected.Template.FindName("Row", selected) is Border row && row.Background == FindResource("SelectionSurface") &&
            folder.Template.FindName("Row", folder) is Border, "file or directory skipped the project tree template");
        await sourceFolding!.RefreshAsync();
        // 为离线预览提供与示例源码对应的符号，不启动语言服务。
        static CodeDocumentSymbol Symbol(string name, string detail, int kind, int line, int column)
        {
            var range = new CodeRange(new(line, column), new(line, column + name.Length));
            return new(name, detail, kind, range, range, []);
        }
        outlineDocument = SourceEditor.Document;
        outlineVersion = outlineDocument.Version;
        outlineText = outlineDocument.Text;
        outlineSymbols = [Symbol("duty", "uint8_t[4]", 13, 6, 15), Symbol("update_channels", "void (void)", 12, 8, 12),
            Symbol("main", "int (void)", 12, 16, 4)];
        OutlineTree.IsEnabled = true;
        // 只在内存示例中展示可操作状态，不触发编译、下载、调试或探针枚举。
        var enabledBefore = (BuildButton.IsEnabled, DownloadButton.IsEnabled, DebugStartButton.IsEnabled,
            DownloadProbePicker.IsEnabled, DownloadSettingsButton.IsEnabled);
        BuildButton.IsEnabled = DownloadButton.IsEnabled = DebugStartButton.IsEnabled = true;
        DownloadProbePicker.IsEnabled = DownloadSettingsButton.IsEnabled = true;
        foreach (var (theme, file) in new[] { (ThemeService.Dark, "workspace-dark.png"), (ThemeService.Light, "workspace-light.png") })
        {
            ApplyTheme(theme);
            RenderOutline();
            await Settle();
            Check(BuildButton.Background == FindResource("Accent") && BuildButton.Foreground == FindResource("OnAccent") &&
                OutlineRailButton.Background == FindResource("SelectionSurface") &&
                OutlineRailButton.Template.FindName("Edge", OutlineRailButton) is Border { IsVisible: true, HorizontalAlignment: HorizontalAlignment.Right }, "header or outline selection ignored " + theme.Id);
            Render(this, Path.Combine(directory, file));
        }
        // 仅在隔离目录枚举两份夹具，正文从工作台当前缓冲区读取。
        var fixture = Path.Combine(directory, "search-sample");
        foreach (var session in new[] { main, header })
        {
            var path = Path.Combine(fixture, session.Source.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "// on disk\n");
        }
        var currentWidth = ProjectColumn.Width.Value;
        var savedCaret = SourceEditor.CaretOffset;
        projectDirectory = fixture;
        CloseProjectButton.IsEnabled = true;
        SearchRailButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WorkspaceSearch.Pattern.Text = "unused-pattern";
        WorkspaceSearch.Pattern.Text = "duty";
        await workspaceSearchTask;
        await Settle();
        Check(WorkspaceSearch.IsVisible && !LeftToolTabs.IsVisible && WorkspaceSearch.Results.Items.Count == 2 &&
            WorkspaceTabs.SelectedItem == main.Tab && SourceEditor.CaretOffset == savedCaret && !EditReviewTab.IsVisible &&
            SearchRailButton.Background == FindResource("SelectionSurface") && ProjectRailButton.Background != FindResource("SelectionSurface"),
            "project search did not stay in the side pane or did not use the latest query and unsaved buffers");
        Check(WindowCommands.IsAncestorOf(GitHubIdentityButton) && NavigationRail.IsAncestorOf(SerialRailButton) &&
            NavigationRail.IsAncestorOf(SerialPlotRailButton) && NavigationRail.IsAncestorOf(OpenOcdPlotRailButton) &&
            NavigationRail.IsAncestorOf(ExtensionsRailButton) && UtilityRail.IsAncestorOf(HomeRailButton) &&
            UtilityRail.IsAncestorOf(AiToggleButton) && UtilityRail.IsAncestorOf(OutlineRailButton), "activity placement");
        foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light })
        {
            ApplyTheme(theme);
            await Settle();
            Render(this, Path.Combine(directory, $"search-{theme.Id}.png"));
        }
        ProjectRailButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle();
        Check(ProjectColumn.Width.Value == currentWidth && LeftToolTabs.IsVisible && !WorkspaceSearch.IsVisible,
            "switching to project lost the previous pane width");
        ShowWorkspaceSearch(true);
        WorkspaceSearch.Replacement.Text = "pwm_duty";
        await workspaceSearchTask;
        await Settle();
        Render(this, Path.Combine(directory, "replace.png"));
        var plan = WorkspaceSearch.SelectedChanges;
        Check(plan.Count == 2 && WorkspaceSearch.IsReplacing && WorkspaceTabs.SelectedItem == main.Tab, "inline replace preview");
        if (plan.Count == 2)
        {
            var file = plan.Single(p => p.Path == main.Source.RelativePath);
            var hit = file.Matches[0];
            await NavigateMatchAsync(file, hit.Start, hit.Length, CancellationToken.None);
            Check(SourceEditor.SelectedText == file.Before.Substring(hit.Start, hit.Length) && WorkspaceSearch.IsVisible, "clicking a match did not select it in the editor");
            SourceEditor.Select(savedCaret, 0);
            SourceEditor.CaretOffset = savedCaret;
        }
        var originalTypography = typographySettings;
        ApplyTypography(typographySettings with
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
        WorkspaceSearch.Filters.IsChecked = true;
        ProjectColumn.Width = new(216);
        await Settle();
        Check(WorkspaceSearch.Pattern.ActualWidth > 85 && WorkspaceSearch.Results.ActualHeight > 50 &&
            WorkspaceSearch.OptionsBar.ActualWidth <= WorkspaceSearch.ActualWidth, "large search pane clips input or results");
        Render(this, Path.Combine(directory, "search-large.png"));
        ApplyTypography(originalTypography);
        ProjectColumn.Width = new(316);
        WorkspaceSearch.Regex.IsChecked = true;
        WorkspaceSearch.Pattern.Text = "[";
        Check(WorkspaceSearch.SelectedChanges.Count == 0, "stale replacement could still be applied");
        await workspaceSearchTask;
        Check(WorkspaceSearch.Status.Text.Length > 0 && WorkspaceTabs.SelectedItem == main.Tab, "invalid regex redirected editor");
        ClearWorkspaceEditing();
        projectDirectory = null;
        CloseProjectButton.IsEnabled = false;
        report.Add("Project search, inline replacement, activity placement, editor selection and query cancellation checked");
        (BuildButton.IsEnabled, DownloadButton.IsEnabled, DebugStartButton.IsEnabled,
            DownloadProbePicker.IsEnabled, DownloadSettingsButton.IsEnabled) = enabledBefore;
        ApplyTheme(ThemeService.Dark);
        await Settle();
        var fileMenu = (MenuItem)MainMenuItems.Items[0];
        Check(OpenMainMenu(System.Windows.Input.Key.F), "Alt+F did not resolve the File menu");
        await Settle();
        report.Add($"Alt+F main={MainMenuItems.IsOpen}, file={fileMenu.IsSubmenuOpen}, visible={fileMenu.IsVisible}");
        Check(MainMenuItems.IsOpen && fileMenu.IsSubmenuOpen && fileMenu.IsVisible, "Alt+F did not open the File submenu");
        MainMenuItems.IsOpen = false;
        await Settle();
        SourceEditor.Focus();
        SourceEditor.Select(1, 7);
        await Settle();
        Check(OpenMainMenu(System.Windows.Input.Key.E), "Alt+E did not resolve the Edit menu");
        await Settle();
        var editItems = EditorMenu.Items.OfType<MenuItem>();
        var findMenu = editItems.Single(item => item.Command == SourceCommands.Find);
        var copyMenu = editItems.Single(item => item.Command == System.Windows.Input.ApplicationCommands.Copy);
        report.Add($"Edit menu: find {findMenu.IsEnabled}, copy {copyMenu.IsEnabled}, source selection {SourceEditor.SelectionLength}");
        Check(findMenu.IsVisible && findMenu.IsEnabled && copyMenu.IsEnabled, "editor commands unavailable in the main menu");
        if (findMenu.IsEnabled)
        {
            var peer = new System.Windows.Automation.Peers.MenuItemAutomationPeer(findMenu);
            ((System.Windows.Automation.Provider.IInvokeProvider)peer).Invoke();
            await Settle();
            Check(FindPanel.IsVisible && FindText.Text == "include", "menu Find did not reach the active source");
        }
        MainMenuItems.IsOpen = false;
        CloseFind_Click(this, new RoutedEventArgs());
        SourceEditor.Select(0, 0);
        await Settle();
        MainCommandMenu.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle();
        Check(MainMenuItems.IsOpen && MainMenuItems.Items.OfType<MenuItem>().All(item => item.IsVisible),
            "hamburger did not expose menu groups");
        MainMenuItems.IsOpen = false;
        await Settle();
        ProjectSwitcher.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle();
        Check(ProjectSwitcher.ContextMenu is { IsOpen: true } projectMenu && projectMenu.PlacementTarget == ProjectSwitcher,
            "project switcher did not open at the button");
        if (ProjectSwitcher.ContextMenu is { } menu)
        {
            menu.IsOpen = false;
        }
        await Settle();
        ProblemsRailButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle();
        Check(ProblemsGrid.IsVisible && ProblemsRailButton.Background == FindResource("SelectionSurface"), "problems rail did not select output");
        ProblemsRailButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle();
        Check(!BottomPanel.IsVisible && ProblemsRailButton.Background != FindResource("SelectionSurface"), "active output did not collapse");
        BuildRailButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle();
        Check(BuildLog.IsVisible && BuildRailButton.Background == FindResource("SelectionSurface"), "build rail did not restore the panel");
        report.Add("Header switchers, Alt+F, paired tool stripes and output toggling checked");
        channels.IsExpanded = true;
        BottomRow.Height = new(265);
        await Settle();
        ShowBottom(1);
        await Settle();
        Check(Math.Abs(BottomRow.ActualHeight - 265) < 1, "switching output reset a manually resized panel");
        RegistersTab.Visibility = Visibility.Visible;
        LeftToolTabs.SelectedItem = RegistersTab;
        await Settle();
        Check(ProjectRailButton.Background != FindResource("SelectionSurface"), "project rail active on registers tab");
        ProjectRailButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle();
        Check(ProjectTree.IsVisible && ProjectRailButton.Background == FindResource("SelectionSurface"),
            "project rail did not return from registers to the project tree");
        RegistersTab.Visibility = Visibility.Collapsed;
        ApplyTypography(typographySettings with
        {
            FontSize = 24
        });
        Width = 1100;
        Height = 720;
        await Settle();
        Check(NavigationRail.ActualWidth == 48 && UtilityRail.ActualWidth == 48 &&
            ProjectRailButton.Template.FindName("RailLabel", ProjectRailButton) is TextBlock { IsVisible: false } &&
            ProjectRailButton.IsVisible && BuildTargetBadge.IsVisible, "compact rails or target unavailable");
        Check(Grid.GetRow(MainToolbar) == 1 && MainToolbar.TranslatePoint(new(), TitleBar).Y >= WindowCommands.ActualHeight &&
            MainToolbar.ActualWidth <= TitleBar.ActualWidth && ProjectSwitcher.IsVisible, "large toolbar failed to fit below window controls");
        var toolbarLines = CancelButton.TranslatePoint(new(), MainToolbar).Y - BuildButton.TranslatePoint(new(), MainToolbar).Y;
        report.Add($"1100 x 720 at 24: toolbar {MainToolbar.ActualHeight}, build/stop row difference {toolbarLines}");
        Check(Math.Abs(toolbarLines) < 5, "core toolbar actions on different rows");
        Check(EditorPosition.ActualHeight >= EditorPosition.FontSize && BuildAssemblyButton.ActualHeight >= FontSize + 5,
            "editor commands or position clipped at 24");
        Render(this, Path.Combine(directory, "compact.png"));

        ProjectColumn.Width = new(520);
        AiSidebarColumn.Width = new(480);
        AiSidebarSplitterColumn.Width = new(5);
        AiSidebar.Visibility = AiSidebarSplitter.Visibility = Visibility.Visible;
        BottomRow.Height = new(640);
        await Settle();
        report.Add($"combined panes: tree {ProjectColumn.ActualWidth}, AI {AiSidebarColumn.ActualWidth}, editor {WorkspaceTabs.ActualWidth} x {WorkspaceTabs.ActualHeight}, output {BottomRow.ActualHeight}");
        Check(WorkspaceTabs.ActualHeight >= 200 && WorkspaceTabs.ActualWidth >= 350, "panes squeezed out editor");
        Check(BottomPanel.TranslatePoint(new(0, BottomPanel.ActualHeight), this).Y <= Status.TranslatePoint(new(), this).Y &&
            AiSidebar.TranslatePoint(new(AiSidebar.ActualWidth, 0), this).X <= ActualWidth, "panes overflowed window");
        var preferences = CaptureWorkbenchLayout();
        Check(preferences.ProjectWidth == 520 && preferences.BottomHeight == 640, "temporary fit changed layout preferences");
        Render(this, Path.Combine(directory, "combined.png"));
        Width = MinWidth;
        Height = MinHeight;
        await Settle();
        Check(WorkspaceTabs.ActualHeight >= 200 && WorkspaceTabs.ActualWidth >= 350 && ProjectTree.ActualHeight >= 80,
            "minimum window hides editor or tree");
        Check(CancelButton.TranslatePoint(new(), MainToolbar).Y < 10 && MainToolbar.DesiredSize.Width <= TitleBar.ActualWidth &&
            MainToolbar.TranslatePoint(new(MainToolbar.ActualWidth, 0), TitleBar).X <= TitleBar.ActualWidth, "minimum toolbar overflow");
        Check(ProjectColumn.Width.Value == 520 && BottomRow.Height.Value == 640, "minimum fit altered requested sizes");
        Check(EditorBreadcrumb.ActualWidth >= EditorBreadcrumb.FontSize * 3 &&
            OutlineToggle.TranslatePoint(new(OutlineToggle.ActualWidth, 0), EditorSurface).X <=
                BuildAssemblyButton.TranslatePoint(new(), EditorSurface).X, "editor path or tools clipped at minimum width");
        BottomRow.Height = new(100);
        await Settle();
        Check(DeviceLog.ActualHeight > FontSize + 20, "wrapped tabs covered output");
        BottomTabs.SelectedItem = ProjectTerminalTab;
        await Settle();
        var follow = ProjectTerminal.FollowCheck;
        var input = ProjectTerminal.CommandInput;
        Check(!input.IsEnabled && !ProjectTerminal.StartButton.IsEnabled && !ProjectTerminal.InterruptButton.IsEnabled,
            "terminal actions enabled without an open project");
        report.Add($"Terminal {ProjectTerminal.ActualWidth} x {ProjectTerminal.ActualHeight}, output {ProjectTerminal.OutputEditor.ActualHeight}, input {input.ActualHeight}");
        Check(ProjectTerminal.OutputEditor.ActualHeight >= 32 && input.ActualHeight >= FontSize &&
            input.TranslatePoint(new(0, input.ActualHeight), BottomPanel).Y <= BottomPanel.ActualHeight &&
            follow.TranslatePoint(new(follow.ActualWidth, 0), ProjectTerminal).X <= ProjectTerminal.ActualWidth,
            "terminal tab clipped controls or output");
        Render(this, Path.Combine(directory, "terminal-minimum.png"));
        ShowBottom(1);
        await Settle();
        Check(BottomRow.Height.Value == 100 && BottomRow.ActualHeight < 250, "terminal overwrote preferred output height");
        BottomRow.Height = new(640);
        await Settle();
        Render(this, Path.Combine(directory, "minimum.png"));
        BeginBuildOutput("编译固件", compiling: true);
        ReportBuildToolLine("[3/8] Building C object src/main.c.obj");
        await Settle();
        Check(!BuildLog.IsVisible && BuildProgress.IsVisible && BuildProgress.Value == 37.5 &&
            BuildProgress.TranslatePoint(new(), this).X < 20 && BuildProgressLabel.ActualHeight >= Status.FontSize &&
            Status.ActualWidth > 0 && StatusProductVersion.TranslatePoint(new(StatusProductVersion.ActualWidth, 0), this).X <= ActualWidth,
            "Ninja progress fits the lower left with the build log hidden at 24");
        Render(this, Path.Combine(directory, "build-progress-minimum.png"));
        FinishBuildOutput("编译失败", false);
        Check(BuildProgressPanel.Visibility == Visibility.Collapsed, "failed build releases status space");
        BeginBuildOutput("编译固件", compiling: true);
        ReportBuildToolLine("[75%] Building C object src/main.c.obj");
        Check(BuildProgress.Value == 75, "compiler-reported percentage after a failed build");
        FinishBuildOutput("编译完成", true);
        Check(BuildProgressPanel.Visibility == Visibility.Collapsed, "successful build releases status space");
        Width = 1720;
        Height = 1120;
        ApplyTheme(ThemeService.Light);
        ApplyTypography(typographySettings with
        {
            FontSize = 13
        });
        await Settle();
        Check(ProjectColumn.ActualWidth == 520 && AiSidebarColumn.ActualWidth == 480 && BottomRow.ActualHeight == 640, "larger window did not restore panes");
        Check(OutlineToggle.Content is "文件结构" && BuildAssemblyButton.Content is "查看汇编",
            "wide editor did not restore tool labels");
        Check(SingleHeader() && DownloadProbeLabel.IsVisible, "wide window failed to restore unified header and probe label");
        Render(this, Path.Combine(directory, "restored.png"));
        ToggleBottom_Click(this, new());
        ToggleProject_Click(this, new());
        await Settle();
        Check(ProjectRailButton.Background != FindResource("SelectionSurface"), "hidden project rail kept its selection");
        Check(BottomRow.ActualHeight == 0 && BottomDividerRow.ActualHeight == 0 && ProjectColumn.ActualWidth == 0,
            "collapsed panels left unused space");
        ToggleBottom_Click(this, new());
        ToggleProject_Click(this, new());
        await Settle();
        Check(ProjectColumn.ActualWidth == 520 && BottomRow.ActualHeight == 640, "reopening lost panel sizes");

        var created = new List<EditorDocumentSession>();
        start = GC.GetAllocatedBytesForCurrentThread();
        clock.Restart();
        for (int i = 0; i < 100; ++i)
        {
            created.Add(AddEditor(new SourceDocument($"extras/test_{i:D3}.c", "// test\n", Encoding.UTF8, "", false)));
        }
        foreach (var document in created)
        {
            RemoveEditor(document);
        }
        clock.Stop();
        report.Add($"100 background tabs open + close: {clock.Elapsed.TotalMilliseconds:F1} ms, UI thread allocations {GC.GetAllocatedBytesForCurrentThread() - start:N0} bytes");
        var other = AddEditor(new SourceDocument("other/main.c", "// alternative\n", Encoding.UTF8, "", false));
        Check(main.Label.Text.Contains("src") && other.Label.Text.Contains("other"), "duplicate names did not show directories");
        RemoveEditor(other);
        Check(main.Label.Text == "main.c", "stale duplicate caption after close");

        var side = AddEditor(new SourceDocument("inc/motor_channels.h",
            string.Concat(Enumerable.Range(0, 120).Select(i => $"#define MOTOR_{i:D3} {i}\n")), Encoding.UTF8, "", false));
        ShowDocument(main.Tab);
        MoveEditorGroup(side, 1);
        ShowDocument(main.Tab);
        await Settle();
        mirrorEditor.ScrollToVerticalOffset(420);
        await Settle();
        var scroll = mirrorEditor.VerticalOffset;
        start = GC.GetAllocatedBytesForCurrentThread();
        clock.Restart();
        for (int i = 0; i < 30; ++i)
        {
            ShowDocument(i % 2 == 0 ? header.Tab : main.Tab);
        }
        clock.Stop();
        report.Add($"30 split tab switches: {clock.Elapsed.TotalMilliseconds:F1} ms, UI thread allocations {GC.GetAllocatedBytesForCurrentThread() - start:N0} bytes");
        await Settle();
        report.Add($"other group scroll: {scroll} -> {mirrorEditor.VerticalOffset}");
        Check(scroll > 0 && Math.Abs(scroll - mirrorEditor.VerticalOffset) < 1, "switching left tabs reset the other group");
        ApplyTypography(typographySettings with
        {
            FontSize = 24
        });
        Width = MinWidth;
        Height = MinHeight;
        await Settle();
        Render(this, Path.Combine(directory, "split.png"));
        report.Add($"compact split: active {SourceEditor.ActualWidth} x {SourceEditor.ActualHeight}, other {mirrorEditor.ActualWidth} x {mirrorEditor.ActualHeight}");
        Check(SourceEditor.ActualWidth >= 340 && mirrorEditor.ActualWidth >= 340 && SourceEditor.ActualHeight >= 45 && mirrorEditor.ActualHeight >= 45,
            "compact split covered source");
        Check(secondaryTabs!.TranslatePoint(new(), WorkspaceTabs).Y >= WorkspaceTabs.ActualHeight &&
            secondaryTabs.TranslatePoint(new(secondaryTabs.ActualWidth, 0), this).X <= AiSidebar.TranslatePoint(new(), this).X &&
            secondaryTabs.TranslatePoint(new(0, secondaryTabs.ActualHeight), this).Y <= BottomPanel.TranslatePoint(new(), this).Y,
            "compact split is outside the visible work area");
        Check(BuildAssemblyButton.TranslatePoint(new(BuildAssemblyButton.ActualWidth, 0), EditorSurface).X <= EditorSurface.ActualWidth,
            "split clips editor commands");
        ShowFindReplace(true);
        FindText.Text = "main";
        await Settle();
        Render(this, Path.Combine(directory, "split-find.png"));
        report.Add($"split search: active {SourceEditor.ActualHeight}, other {mirrorEditor.ActualHeight}, status {FindStatus.ActualWidth}");
        Check(FindText.IsVisible && ReplaceText.IsVisible && FindStatus.ActualWidth >= 100 && SourceEditor.ActualHeight >= 35 &&
            mirrorEditor.ActualHeight >= 35 && CompactPosition.IsVisible && CompactPosition.Text == EditorPosition.Text,
            "compact replace hides its results or position");
        ShowDocument(WelcomeTab);
        await Settle();
        Check(!FindPanel.IsVisible && !CompactPosition.IsVisible, "file search remained over a utility tab");
        ShowDocument(main.Tab);
        await Settle();
        Check(FindPanel.IsVisible && FindText.Text == "main", "file search lost its input after returning to source");
        CloseFind_Click(this, new());
        await Settle();
        ShowDocument(side.Tab);
        await Settle();
        Check(mirroredSession == main && SourceEditor.Document == side.Buffer && SourceEditor.VerticalOffset > 0, "promoting the other group lost its viewport");
        ToggleBottom_Click(this, new());
        ToggleProject_Click(this, new());
        Width = 1720;
        Height = 950;
        await Settle();
        Render(this, Path.Combine(directory, "split-wide.png"));
        Check(SourceEditor.ActualWidth >= 340 && mirrorEditor.ActualWidth >= 340 &&
            secondaryTabs!.TranslatePoint(new(), editorGroups!).X > 340, "wide split did not return to columns");
        MergeEditorGroups();
        await Settle();
        Check(secondaryTabs!.Visibility == Visibility.Collapsed && mirroredSession is null && WorkspaceTabs.ActualWidth == editorGroups!.ActualWidth,
            "merging kept an empty split");

        // 在两侧工具和输出面板均展开的实际文档视口中检查表单，不以控件自身的尺寸代替可见范围。
        ApplyTypography(originalTypography with
        {
            FontSize = 24
        });
        Width = MinWidth;
        Height = MinHeight;
        ShowLeftPanel(search: false);
        ShowBottom(1);
        AiSidebar.Visibility = AiSidebarSplitter.Visibility = Visibility.Visible;
        AiSidebarColumn.Width = new(480);
        AiSidebarSplitterColumn.Width = new(5);
        BottomRow.Height = new(640);
        await Settle();
        async Task CheckReachable(FrameworkElement field, ScrollViewer page, string label)
        {
            field.BringIntoView();
            await Settle();
            var bounds = field.TransformToAncestor(page).TransformBounds(new Rect(field.RenderSize));
            report.Add($"{label} in {page.ViewportWidth} x {page.ViewportHeight}: {bounds}");
            Check(field.IsVisible && bounds.Width > 60 && bounds.Height >= field.MinHeight && bounds.Top >= -1 &&
                bounds.Left >= -1 && bounds.Right <= page.ViewportWidth + 1 && bounds.Bottom <= page.ViewportHeight + 1,
                label + " outside the scrollable document");
        }
        ShowDocument(PackagesTab);
        await Settle();
        await CheckReachable(VendorPicker, PackagesScroll, "vendor");
        await CheckReachable(PackPicker, PackagesScroll, "device pack");
        Render(this, Path.Combine(directory, "device-pickers-24.png"));
        await CheckReachable(ProjectName, PackagesScroll, "project name");
        await CheckReachable(CreateProjectButton, PackagesScroll, "create project");
        Render(this, Path.Combine(directory, "create-24.png"));
        NewProjectPanel.Visibility = Visibility.Collapsed;
        ProjectDetailsPanel.Visibility = EspressifModulePanel.Visibility = Visibility.Visible;
        await Settle();
        await CheckReachable(EspressifFlashFrequencyPicker, PackagesScroll, "Flash frequency");
        await CheckReachable(EspressifPsramSizeBox, PackagesScroll, "PSRAM size");
        Check(FlashFields.Columns == 1 && PsramFields.Columns == 1 && EspressifFlashFrequencyPicker.ActualWidth > 200,
            "compact module parameters were squeezed horizontally");
        Render(this, Path.Combine(directory, "esp-24.png"));
        ShowDocument(ExtensionsTab);
        await Settle();
        await CheckReachable(SkillsRefreshButton, ExtensionsScroll, "refresh skills");
        await CheckReachable(DecodePluginButton, ExtensionsScroll, "run decoder");
        ShowDocument(LabTab);
        await Settle();
        await CheckReachable(RecordButton, LabScroll, "record simulated data");
        Check(Plot.ActualHeight >= 150, "simulation chart collapsed");
        Render(this, Path.Combine(directory, "simulation-24.png"));
        ShowDocument(StcDownloadTab);
        StcDownloadTarget.Text = "IAP15F2K61S2";
        StcDownloadPageStatus.Text = string.Concat(Enumerable.Repeat("下载配置有未保存的修改。", 6));
        await Settle();
        var save = SaveStcHardwareButton.TransformToAncestor(StcPage).TransformBounds(new Rect(SaveStcHardwareButton.RenderSize));
        report.Add($"STC {StcPage.ActualWidth} x {StcPage.ActualHeight}: save {save}, form height {StcFormScroll.ViewportHeight}");
        Check(save.Right <= StcPage.ActualWidth && save.Bottom <= StcPage.ActualHeight &&
            StcFormScroll.ViewportHeight >= 32 && StcStatusScroll.ScrollableHeight > 0, "download fields or save action lost under long diagnostics");
        Render(this, Path.Combine(directory, "stc-header-24.png"));
        await File.WriteAllTextAsync(Path.Combine(directory, "preview-output.txt"), BuildLog.Text);
        await File.WriteAllLinesAsync(Path.Combine(directory, "measurements.txt"), report.Concat(failures));
        if (failures.Count != 0)
        {
            throw new InvalidOperationException(string.Join(", ", failures));
        }
        await File.WriteAllLinesAsync(Path.Combine(directory, "result.txt"), report);
    }
}
