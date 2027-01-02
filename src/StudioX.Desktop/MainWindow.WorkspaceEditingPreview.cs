namespace StudioX.Desktop;

using System.Windows.Threading;
using StudioX.Application;
using StudioX.Application.Editing;
using StudioX.Foundation;

public partial class MainWindow
{
    public async Task RenderWorkspaceEditingPreviewAsync(string directory, string fixture, bool restore)
    {
        editorPersistenceEnabled = true;
        var checks = new List<string>();
        void Check(bool condition, string message)
        {
            if (!condition)
            {
                File.WriteAllText(Path.Combine(directory, "failed-editor-state.json"), System.Text.Json.JsonSerializer.Serialize(new
                {
                    message,
                    status = Status.Text,
                    log = BuildLog.Text,
                    languageReady = services.Intelligence.IsReady,
                    CanNavigateCode,
                    NavigationReady,
                    offset = SourceEditor.CaretOffset,
                    text = SourceEditor.Text,
                    references = PythonReferences.Items.Count,
                    referencesSelected = WorkspaceTabs.SelectedItem == PythonReferencesTab,
                    referenceStatus = PythonReferencesStatus.Text,
                    languageLog = services.Intelligence.DrainLog()
                }, JsonStore.Options));
                throw new InvalidOperationException(message);
            }
            checks.Add(message);
        }
        if (restore)
        {
            var expected = await JsonStore.ReadAsync<EditorWorkspaceSnapshot>(Path.Combine(directory, "expected-editor-session.json"));
            await RestoreLastEditorSessionAsync();
            var actual = CaptureEditorWorkspace();
            Check(actual.Project == expected.Project && actual.ActivePath == expected.ActivePath, "restart restores project and selected tab");
            Check(actual.Documents.Count == expected.Documents.Count && actual.Documents.Select(d => d.Path).SequenceEqual(expected.Documents.Select(d => d.Path)), "restart restores tab order");
            Check(actual.Documents.Zip(expected.Documents).All(pair => pair.First.Draft == pair.Second.Draft && pair.First.Baseline == pair.Second.Baseline), "restart restores unsaved buffers and disk baselines");
            Check(actual.Documents.Zip(expected.Documents).All(pair => pair.First.Caret == pair.Second.Caret && pair.First.SelectionStart == pair.Second.SelectionStart && pair.First.SelectionLength == pair.Second.SelectionLength), "restart restores caret and selection");
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.Render);
            Render(this, Path.Combine(directory, "session-restored.png"));
            await File.WriteAllTextAsync(Path.Combine(directory, "recovery-result.txt"), "PASS " + checks.Count + "\n" + string.Join('\n', checks));
            return;
        }
        await OpenProjectAsync(fixture, CancellationToken.None);
        Check(projectDirectory == fixture && activeEditor is not null, "generic ARM project opens without hardware");
        var source = activeEditor!.Source;
        var dirty = source.Text + "// shared_value draft\n";
        SourceEditor.Text = dirty;
        SourceEditor.Select(0, 4);
        ShowWorkspaceSearch(false);
        WorkspaceSearch.Pattern.Text = "shared_value";
        ShowWorkspaceSearch(true);
        Check(WorkspaceSearch.Pattern.Text == "shared_value", "switching to replacement keeps the typed query instead of an inactive source selection");
        SourceEditor.Select(0, 0);
        Check(WorkspaceSearch.IsVisible && !LeftToolTabs.IsVisible && WorkspaceTabs.SelectedItem == activeEditor.Tab,
            "project replace keeps the active source tab");
        WorkspaceSearch.Replacement.Text = "counter";
        WorkspaceSearch.WholeWord.IsChecked = true;
        WorkspaceSearch.MatchCase.IsChecked = true;
        WorkspaceSearch.Include.Text = "src/*.c;include/*.h";
        await SearchWorkspaceAsync(immediate: true);
        Check(WorkspaceSearch.SelectedChanges.Count == 3, "project replacement preview includes three files");
        var reviewStatus = EditReview.Status.Text;
        await ApplyWorkspaceChangesAsync(CancellationToken.None);
        Check(WorkspaceSearch.Undo.IsVisible && !EditReview.Undo.IsEnabled && EditReview.Status.Text == reviewStatus,
            "sidebar replacement owns its undo and leaves the review page alone");
        Check(editorDocuments.Count == 3 && editorDocuments.All(e => e.IsDirty), "batch changes open closed files as unsaved editor tabs");
        Check((await services.Files.ReadAsync(fixture, "src/main.c")).Text == source.Text, "batch application does not write disk");
        FindEditor("src/main.c")!.Buffer.UndoStack.Undo();
        Check(FindEditor("src/main.c")!.Buffer.Text == dirty, "one Ctrl+Z restores a file including its prior draft");
        try
        {
            await UndoWorkspaceChangesAsync();
            throw new InvalidOperationException("Expected stale batch undo rejection");
        }
        catch (StudioXException ex) when (ex.Code == "WORKSPACE_UNDO_STALE")
        {
            Check(true, "batch undo rejects independently changed buffers");
        }
        FindEditor("src/main.c")!.Buffer.UndoStack.Redo();
        await UndoWorkspaceChangesAsync();
        Check(!WorkspaceSearch.Undo.IsVisible && EditReview.Status.Text == reviewStatus,
            "undoing a sidebar replacement does not report a review operation");
        Check(FindEditor("src/main.c")!.Buffer.Text == dirty && !FindEditor("src/other.c")!.IsDirty, "batch undo restores all earlier buffer states");
        await SearchWorkspaceAsync(immediate: true);
        foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light })
        {
            ApplyTheme(theme);
            UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.Render);
            Render(this, Path.Combine(directory, "workspace-search-" + theme.Id + ".png"));
        }
        await File.WriteAllLinesAsync(Path.Combine(directory, "search-checks.txt"), checks);
        ApplyTheme(ThemeService.Dark);
        ShowDocument(FindEditor("src/main.c")!.Tab);
        SourceEditor.CaretOffset = dirty.IndexOf("shared_value", StringComparison.Ordinal);
        QueuePythonReferences();
        await navigationTask;
        Check(PythonReferences.Items.Count >= 4 && WorkspaceTabs.SelectedItem == PythonReferencesTab, "C/C++ references route to shared results page");
        ShowDocument(FindEditor("src/main.c")!.Tab);
        var rename = await services.Intelligence.RenameAsync("src/main.c", dirty, dirty.IndexOf("shared_value", StringComparison.Ordinal),
            "shared_value", "shared_counter", CaptureWorkspaceBuffers());
        workspaceEditProject = fixture;
        EditReview.SetResult(rename, "语义重命名 shared_value → shared_counter");
        EditReview.Files.SelectedItem = EditReview.Files.Items.Cast<WorkspaceChangeRow>().Single(r => r.Path == "src/main.c");
        EditReview.ResultTabs.SelectedIndex = 1;
        ShowDocument(EditReviewTab);
        await Dispatcher.InvokeAsync(() =>
        {
        }, DispatcherPriority.Render);
        Render(this, Path.Combine(directory, "semantic-rename.png"));
        await ApplyWorkspaceChangesAsync(CancellationToken.None, review: true);
        Check(EditReview.Undo.IsEnabled && !WorkspaceSearch.Undo.IsVisible && WorkspaceSearch.SelectedChanges.Count == 0 &&
            WorkspaceSearch.Status.Text != EditReview.Status.Text, "review owns its undo and invalidates stale sidebar matches");
        Check(FindEditor("src/other.c")!.Buffer.Text.Contains("int shared_value = 7; return shared_value;", StringComparison.Ordinal), "UI semantic rename preserves local shadow");
        await UndoWorkspaceChangesAsync();
        ShowDocument(FindEditor("src/main.c")!.Tab);
        SourceEditor.Text = dirty.Replace("return shared_value + helper()", "return missing_value + helper()", StringComparison.Ordinal);
        QueueLiveDiagnostics();
        for (var attempt = 0; attempt < 60 && !problemRows.Any(r => r.Message.Contains("missing_value", StringComparison.Ordinal)); attempt++)
        {
            await Task.Delay(150);
        }
        Check(problemRows.Any(r => r.Origin.StartsWith("实时", StringComparison.Ordinal) && r.Message.Contains("missing_value", StringComparison.Ordinal)), "actual editor shows live clangd error in problems panel");
        Check(diagnosticRenderer!.Markers.Any(m => m.Diagnostic.Message.Contains("missing_value", StringComparison.Ordinal)), "live error underlined in source editor");
        var dependency = FindEditor("include/shared.h")!;
        dependency.Buffer.Text = dependency.Buffer.Text.Replace("helper", "renamed_helper", StringComparison.Ordinal);
        Check(problemRows.Length == 0 && diagnosticRenderer.Markers.Count == 0, "editing inactive header revokes displayed diagnostics immediately before debounce");
        Check(ProblemsTab.Header.ToString()!.Contains("等待停笔", StringComparison.Ordinal), "zero visible problems while typing is explicitly labeled as waiting for idle");
        SourceEditor.Text = dirty;
        for (var attempt = 0; attempt < 60 && !problemRows.Any(r => r.Message.Contains("helper", StringComparison.Ordinal)); attempt++)
        {
            await Task.Delay(150);
        }
        Check(problemRows.Any(r => r.Origin.StartsWith("实时", StringComparison.Ordinal) && r.Message.Contains("helper", StringComparison.Ordinal)), "dependent editor shows actual error from unsaved header");
        await CloseWorkspaceTabAsync(dependency.Tab, _ => System.Windows.MessageBoxResult.No);
        Check(FindEditor("include/shared.h") is null && problemRows.Length == 0, "closing inactive dirty header immediately clears its dependent errors");
        for (var attempt = 0; attempt < 60 && !services.Intelligence.GetDiagnostics().Any(b => b.Path == "src/main.c" && b.Text == dirty && b.IsComplete); attempt++)
        {
            await Task.Delay(150);
        }
        RefreshDiagnosticMarkers();
        Check(services.Intelligence.GetDiagnostics().Any(b => b.Path == "src/main.c" && b.Text == dirty && b.IsComplete && b.Items.All(i => i.Severity != 1)) && problemRows.All(r => r.Origin != "实时 · clangd" || !r.Message.Contains("helper", StringComparison.Ordinal)), "discarding header draft reparses unchanged source and restores clean live result");
        SourceEditor.Text = dirty.Replace("return shared_value + helper()", "return missing_value + helper()", StringComparison.Ordinal);
        for (var attempt = 0; attempt < 60 && !problemRows.Any(r => r.Message.Contains("missing_value", StringComparison.Ordinal)); attempt++)
        {
            await Task.Delay(150);
        }
        Check(problemRows.Any(r => r.Message.Contains("missing_value", StringComparison.Ordinal)), "subsequent editor change still publishes a new real error");
        var existingBuildLog = BuildLog.Text;
        var existingBottomTab = BottomTabs.SelectedIndex;
        var existingCaret = SourceEditor.CaretOffset;
        var existingText = SourceEditor.Text;
        services.Intelligence.RecordAnalysisLog("clangd: IncludeCleaner: Failed to get an entry for resolved path LED: no such file or directory");
        await RecordAnalysisFailureAsync("实时诊断", new ArgumentOutOfRangeException("position", "OUT_OF_RANGE 原始诊断"));
        await RecordAnalysisFailureAsync("悬停信息", new IOException("文件不是 UTF-8 / 带 BOM 的 UTF-16 文本，暂不支持此编码。"));
        Check(BuildLog.Text == existingBuildLog && BottomTabs.SelectedIndex == existingBottomTab && SourceEditor.Text == existingText &&
            SourceEditor.CaretOffset == existingCaret, "background analysis failures do not append build output, switch panels or disturb editor content and caret");
        var logWindow = new AnalysisLogWindow(services.Intelligence) { Owner = this };
        await logWindow.RefreshAsync();
        Check(logWindow.LogText.IsReadOnly && logWindow.LogText.Text.Contains("IncludeCleaner", StringComparison.Ordinal) &&
            logWindow.LogText.Text.Contains("ArgumentOutOfRangeException", StringComparison.Ordinal) && logWindow.LogText.Text.Contains("暂不支持此编码", StringComparison.Ordinal),
            "explicit analysis log viewer retains tool messages and original exceptions");
        logWindow.Show();
        await Dispatcher.InvokeAsync(() =>
        {
        }, DispatcherPriority.Render);
        Render(logWindow, Path.Combine(directory, "language-analysis-log.png"));
        logWindow.Close();
        QueueLiveDiagnostics();
        RefreshDiagnosticMarkers();
        Check(services.Intelligence.GetDiagnostics().Any(b => b.Items.Any(i => i.Message.Contains("missing_value", StringComparison.Ordinal))) &&
            problemRows.All(r => !r.Origin.StartsWith("实时", StringComparison.Ordinal)) && diagnosticRenderer.Markers.Count == 0,
            "early clangd results from completion remain hidden until editing has been idle");
        var typingChecks = true;
        for (var edit = 0; edit < 5; edit++)
        {
            await Task.Delay(220);
            QueueLiveDiagnostics();
            RefreshDiagnosticMarkers();
            typingChecks &= diagnosticDebounce.IsEnabled && problemRows.All(r => !r.Origin.StartsWith("实时", StringComparison.Ordinal));
        }
        Check(typingChecks && diagnosticDebounce.Interval == TimeSpan.FromMilliseconds(1500), "continued typing restarts the 1.5-second quiet interval without flashing early errors");
        for (var attempt = 0; attempt < 60 && !problemRows.Any(r => r.Message.Contains("missing_value", StringComparison.Ordinal)); attempt++)
        {
            await Task.Delay(100);
        }
        Check(problemRows.Any(r => r.Message.Contains("missing_value", StringComparison.Ordinal)) && BuildLog.Text == existingBuildLog,
            "valid errors return after idle while the build output stays unchanged");
        ShowBottom(4);
        UpdateLayout();
        await Dispatcher.InvokeAsync(() =>
        {
        }, DispatcherPriority.ContextIdle);
        UpdateLayout();
        Check(ProblemsGrid.ActualWidth > 600 && ProblemsGrid.Columns[^1].ActualWidth > 200, "problems panel columns remain readable after layout");
        Render(this, Path.Combine(directory, "live-diagnostics.png"));
        SourceEditor.Select(0, 4);
        SourceEditor.CaretOffset = 4;
        CaptureEditorView();
        await editorCheckpointTask;
        await PersistEditorCheckpointAsync();
        await JsonStore.WriteAsync(Path.Combine(directory, "expected-editor-session.json"), CaptureEditorWorkspace());
        await File.WriteAllTextAsync(Path.Combine(directory, "result.txt"), "PASS " + checks.Count + "; real WPF + clangd; no hardware\n" + string.Join('\n', checks));
    }
}
