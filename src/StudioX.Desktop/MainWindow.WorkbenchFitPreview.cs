namespace StudioX.Desktop;

using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using StudioX.Application;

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
        for (int i = 0; i < 200; i++)
        {
            folder.Items.Add(new TreeViewItem { Header = FileLabel($"channel_{i:D3}.c", false) });
        }
        BuildConfiguration.Text = "motor_control · Debug";
        updatingDownloadPicker = true;
        DownloadProbePicker.ItemsSource = new[] { new { Id = "cmsis-dap", DisplayName = "DAP-Link (CMSIS-DAP)" } };
        DownloadProbePicker.SelectedIndex = 0;
        updatingDownloadPicker = false;
        ShowSource(new SourceDocument("src/main.c", "#include \"motor.h\"\r\n\r\nint main(void) {\r\n    while (1) {}\r\n}\r\n", Encoding.UTF8, "", false));
        var main = activeEditor!;
        ShowSource(new SourceDocument("include/motor.h", "#pragma once\nvoid start_motor(void);\n", Encoding.UTF8, "", false));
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
        BottomRow.Height = new(265);
        await Settle();
        ShowBottom(1);
        await Settle();
        Check(Math.Abs(BottomRow.ActualHeight - 265) < 1, "switching output reset a manually resized panel");
        ApplyTypography(typographySettings with
        {
            FontSize = 24
        });
        Width = 1100;
        Height = 720;
        await Settle();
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
        Check(CancelButton.TranslatePoint(new(), MainToolbar).Y < 10, "minimum toolbar overflow");
        Check(ProjectColumn.Width.Value == 520 && BottomRow.Height.Value == 640, "minimum fit altered requested sizes");
        BottomRow.Height = new(100);
        await Settle();
        Check(DeviceLog.ActualHeight > FontSize + 20, "wrapped tabs covered output");
        BottomRow.Height = new(640);
        await Settle();
        Render(this, Path.Combine(directory, "minimum.png"));
        Width = 1720;
        Height = 1120;
        ApplyTheme(ThemeService.Light);
        ApplyTypography(typographySettings with
        {
            FontSize = 13
        });
        await Settle();
        Check(ProjectColumn.ActualWidth == 520 && AiSidebarColumn.ActualWidth == 480 && BottomRow.ActualHeight == 640, "larger window did not restore panes");
        Check(NewCaption.IsVisible && AppearanceCaption.IsVisible && DownloadProbeLabel.IsVisible,
            "wide toolbar did not restore captions");
        Render(this, Path.Combine(directory, "restored.png"));
        ToggleBottom_Click(this, new());
        ToggleProject_Click(this, new());
        await Settle();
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
        await File.WriteAllLinesAsync(Path.Combine(directory, "measurements.txt"), report.Concat(failures));
        if (failures.Count != 0)
        {
            throw new InvalidOperationException(string.Join(", ", failures));
        }
        await File.WriteAllLinesAsync(Path.Combine(directory, "result.txt"), report);
    }
}
