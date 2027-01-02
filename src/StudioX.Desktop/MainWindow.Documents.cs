namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using StudioX.Application;

public partial class MainWindow
{
    private readonly List<EditorDocumentSession> editorDocuments = [];
    private EditorDocumentSession? activeEditor;
    private TabItem? EditorTab => activeEditor?.Tab;
    private bool changingEditor;
    private long editorViewRevision;

    private void InitializeDocumentTabs()
    {
        EditorPlaceholder.Content = null;
        WorkspaceTabs.Items.Remove(EditorPlaceholder);
        foreach (var tab in WorkspaceTabs.Items.OfType<TabItem>())
        {
            var label = new TextBlock { Text = tab.Header?.ToString(), VerticalAlignment = VerticalAlignment.Center };
            if (tab == Ag32InterconnectTab)
            {
                interconnectLabel = label;
            }
            if (tab == PluginDetailTab)
            {
                pluginDetailTitle = label;
            }
            tab.Header = CreateTabHeader(tab, label);
            AttachTabMouseActions(tab);
        }
        WorkspaceTabs.SelectionChanged += WorkspaceTabs_SelectionChanged;
    }

    private StackPanel CreateTabHeader(TabItem tab, FrameworkElement label)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(label);
        var icon = new Icon { Kind = "close", Width = 15, Height = 15 };
        icon.SetBinding(StudioX.Desktop.Icon.ForegroundProperty, new Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1) });
        var close = new Button { Content = icon, Style = (Style)FindResource("DocumentTabCloseButton"), ToolTip = "关闭标签 (Ctrl+W)", Tag = tab };
        AutomationProperties.SetName(close, "关闭标签");
        close.Click += async (_, e) =>
        {
            e.Handled = true;
            await RunAsync(_ => CloseWorkspaceTabAsync(tab));
        };
        row.Children.Add(close);
        return row;
    }

    private void AttachTabMouseActions(TabItem tab)
    {
        AttachEditorDrag(tab);
        tab.PreviewMouseDown += async (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle)
            {
                return;
            }
            e.Handled = true;
            await RunAsync(_ => CloseWorkspaceTabAsync(tab));
        };
    }

    private EditorDocumentSession? FindEditor(string path) => editorDocuments.FirstOrDefault(session => string.Equals(session.Source.RelativePath, path, StringComparison.OrdinalIgnoreCase));
    private EditorDocumentSession AddEditor(SourceDocument source) => AddEditor(new EditorDocumentSession(source));

    private EditorDocumentSession AddEditor(EditorDocumentSession session, int? restoreIndex = null)
    {
        var source = session.Source;
        projectChangeSession?.TrackPath(source.RelativePath);
        session.Tab.Tag = session;
        var label = new StackPanel { Orientation = Orientation.Horizontal };
        label.Children.Add(new FileIcon { FileName = source.RelativePath, Width = 19, Height = 19, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
        label.Children.Add(session.Label);
        session.Tab.Header = CreateTabHeader(session.Tab, label);
        session.Changed = (_, _) =>
        {
            UpdateEditorHeader(session);
            QueueMarkdownPreview(session);
            InvalidateBuildAssembly("源码存在修改，请保存并重新编译后查看汇编。");
            guideSaved = false;
            guideBuild = null;
            RefreshFirstProjectGuide();
            QueuePluginDocumentEvent("document.changed", session);
            services.Intelligence.InvalidateDiagnostics();
            // 先进入等待停笔状态，再由清理构建诊断统一刷新一次标记。
            RestartDiagnosticDebounce();
            ClearBuildDiagnostics();
            agentEditorSession?.InvalidateValidation();
            CommandManager.InvalidateRequerySuggested();
        };
        session.Buffer.TextChanged += session.Changed;
        editorDocuments.Add(session);
        if (session.Group == 1)
        {
            DocumentTabs(session).Items.Add(session.Tab);
        }
        else
        {
            WorkspaceTabs.Items.Insert(restoreIndex ?? editorDocuments.Count(e => e.Group == 0), session.Tab);
        }
        AttachTabMouseActions(session.Tab);
        if (restoreIndex is null)
        {
            UpdateMatchingHeaders(session);
        }
        QueuePluginDocumentEvent("document.opened", session);
        return session;
    }

    private void WorkspaceTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != WorkspaceTabs && e.Source != secondaryTabs || changingEditor)
        {
            return;
        }
        RefreshPluginActivitySelection();
        CloseCodeAssistance();
        var tabs = (TabControl)e.Source;
        if (tabs.SelectedItem is TabItem { Tag: EditorDocumentSession session })
        {
            ActivateEditor(session);
        }
        else
        {
            CaptureEditorView();
            RefreshSplitMirror();
            UpdateBreakpointCommands();
        }
        if (tabs.SelectedItem is TabItem selected)
        {
            if (ReferenceEquals(selected, firstProjectTab))
            {
                RefreshFirstProjectGuide();
            }
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (tabs.SelectedItem == selected)
                {
                    selected.BringIntoView();
                }
            }, DispatcherPriority.Loaded);
        }
    }

    private void CaptureEditorView()
    {
        if (activeEditor is not { } session || SourceEditor.Document != session.Buffer)
        {
            return;
        }
        CaptureMarkdownOffset();
        session.CaretOffset = SourceEditor.CaretOffset;
        session.SelectionStart = SourceEditor.SelectionStart;
        session.SelectionLength = SourceEditor.SelectionLength;
        session.VerticalOffset = SourceEditor.VerticalOffset;
        session.HorizontalOffset = SourceEditor.HorizontalOffset;
    }

    private void ActivateEditor(EditorDocumentSession session)
    {
        if (activeEditor == session && SourceEditor.Document == session.Buffer)
        {
            // 从工具页切回同一文件时，编辑器未重建，但源码命令需要恢复。
            UpdateBreakpointCommands();
            RefreshSplitMirror();
            FocusDocument();
            return;
        }
        CaptureEditorView();
        CloseCodeAssistance();
        changingEditor = true;
        try
        {
            if (activeEditor is not null)
            {
                activeEditor.Tab.Content = null;
            }
            activeEditor = session;
            if (stackedEditors)
            {
                FitEditorGroups();
            }
            if (buildAssemblyCatalog is not null)
            {
                buildAssembly.SelectSource(session.Source.RelativePath);
            }
            if (mirroredSession == session)
            {
                DetachSplitMirror();
            }
            session.Tab.Content = EditorSurface;
            sourceFolding!.SetDocument(session);
            SourceEditor.IsReadOnly = session.Source.IsReadOnly || services.Debugger.IsActive;
            var start = Math.Clamp(session.SelectionStart, 0, session.Buffer.TextLength);
            SourceEditor.Select(start, Math.Clamp(session.SelectionLength, 0, session.Buffer.TextLength - start));
            SourceEditor.CaretOffset = Math.Clamp(session.CaretOffset, 0, session.Buffer.TextLength);
            RefreshActiveEditorMetadata();
            UpdateEditorPosition();
            UpdateBreakpointAnchors();
            UpdateBreakpointCommands();
            RefreshDebugMarkers();
            var revision = ++editorViewRevision;
            FocusDocument();
            // 文档挂入选中标签后才有正确的滚动范围；过期的恢复任务不可影响后切换的文件。
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (revision != editorViewRevision || activeEditor != session || DocumentTabs(session).SelectedItem != session.Tab)
                {
                    return;
                }
                SourceEditor.UpdateLayout();
                SourceEditor.ScrollToVerticalOffset(session.VerticalOffset);
                SourceEditor.ScrollToHorizontalOffset(session.HorizontalOffset);
            }, DispatcherPriority.Loaded);
        }
        finally
        {
            changingEditor = false;
        }
        RefreshSplitMirror();
        QueueOutlineRefresh(clear: true);
        RestartDiagnosticDebounce();
        RefreshDiagnosticMarkers();
    }

    private void UpdateEditorHeaders()
    {
        ApplyMirrorAppearance();
        // 文件夹改名可同时改变多个标签的同名关系，按名称分组一次即可。
        foreach (var group in editorDocuments.GroupBy(s => Path.GetFileName(s.Source.RelativePath), StringComparer.OrdinalIgnoreCase))
        {
            var duplicate = group.Count() > 1;
            foreach (var session in group)
            {
                session.HasDuplicateName = duplicate;
                UpdateEditorHeader(session);
            }
        }
    }

    private void UpdateMatchingHeaders(EditorDocumentSession changed)
    {
        // 打开和关闭只影响同名标签，输入时复用上一次判定，不遍历其它文档。
        var name = Path.GetFileName(changed.Source.RelativePath.AsSpan());
        EditorDocumentSession? first = null;
        var duplicate = false;
        foreach (var session in editorDocuments)
        {
            if (!Path.GetFileName(session.Source.RelativePath.AsSpan()).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (first is null)
            {
                first = session;
                continue;
            }
            duplicate = true;
            session.HasDuplicateName = true;
            UpdateEditorHeader(session);
        }
        if (first is not null)
        {
            first.HasDuplicateName = duplicate;
            UpdateEditorHeader(first);
        }
    }
    private void UpdateEditorHeader(EditorDocumentSession session)
    {
        var source = session.Source;
        var duplicate = session.HasDuplicateName;
        var dirty = session.IsDirty;
        var state = (source.RelativePath, duplicate, dirty, source.IsMissing, source.IsReadOnly, session.DiskConflict, source.ReadOnlyReason);
        if (session.DisplayedHeader == state)
        {
            return;
        }
        session.DisplayedHeader = state;
        var name = Path.GetFileName(source.RelativePath);
        var directory = duplicate ? Path.GetDirectoryName(source.RelativePath)?.Replace('\\', '/') : null;
        session.Label.Text = name + (duplicate ? " — " + (string.IsNullOrEmpty(directory) ? "根目录" : directory) : "") + (session.Source.IsMissing ? " [已删除]" : session.DiskConflict is not null ? " [磁盘冲突]" : "") + (session.Source.IsReadOnly ? " [只读]" : "") + (dirty ? " •" : "");
        session.Tab.ToolTip = session.Source.RelativePath + (dirty ? "（未保存）" : "") + (session.DiskConflict is { } conflict ? "\n" + conflict : "") + (session.Source.ReadOnlyReason is { } reason ? "\n" + reason : "");
        AutomationProperties.SetName(session.Tab, session.Label.Text);
    }

    private async Task SaveEditorAsync(string directory, EditorDocumentSession session, CancellationToken token)
    {
        if (!session.IsDirty)
        {
            return;
        }
        // 保存的是捕获的标签及其文本快照，异步期间切换文件不会写错文件。
        var text = session.Buffer.Text;
        session.Source = await services.Files.SaveAsync(directory, session.Source, text, token);
        session.DiskConflict = null;
        await ProtectCubeMxSourceAsync(directory, session.Source, "CubeMX 保存后", token);
        guideSaved = true;
        guideBuild = null;
        RefreshFirstProjectGuide();
        QueuePluginDocumentEvent("document.saved", session);
        UpdateEditorHeader(session);
        await PersistBreakpointLinesAsync();
    }
    private async Task SaveAllSourcesAsync(string directory, CancellationToken token)
    {
        RequireAppliedInterconnect();
        var savePinPlan = ag32PinPlanProject == directory && Ag32PinMapping.ExistingPlanner is { HasChanges: true };
        if (savePinPlan && Ag32PinMapping.Planner.Snapshot is { } snapshot && FindEditor(snapshot.SourcePath)?.IsDirty == true)
        {
            throw new StudioX.Foundation.StudioXException("AG32_PIN_PLAN_DIRTY",
                "VE 文本和图形配置同时有修改；请先单独保存 VE 并重新读取图形配置，再保存全部文件。");
        }
        foreach (var session in editorDocuments.ToArray())
        {
            await SaveEditorAsync(directory, session, token);
        }
        if (savePinPlan)
        {
            await SaveAg32PinPlanAsync(directory, token);
        }
    }
    private async void SaveAll_Click(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        await SaveAllSourcesAsync(RequireProject(), token);
        Status.Text = "已保存所有修改的文件。";
    });

    private async Task<bool> ConfirmEditorAsync(EditorDocumentSession session, Func<SourceDocument, MessageBoxResult>? decide = null)
    {
        while (session.IsDirty)
        {
            var result = decide?.Invoke(session.Source) ?? MessageBox.Show(this, $"{session.Source.RelativePath} 尚未保存。\n是否保存后关闭？", "未保存的修改", MessageBoxButton.YesNoCancel, MessageBoxImage.None);
            if (result == MessageBoxResult.Cancel)
            {
                return false;
            }
            if (result == MessageBoxResult.No)
            {
                return true;
            }
            if (result != MessageBoxResult.Yes)
            {
                return false;
            }
            await SaveEditorAsync(RequireProject(), session, CancellationToken.None);
        }
        return true;
    }
    private async Task<bool> ConfirmDocumentsAsync(Func<SourceDocument, MessageBoxResult>? decide = null, bool retainEditorDrafts = false)
    {
        if (!closing && !await ConfirmAg32DraftAsync("离开当前工程"))
        {
            return false;
        }
        if (!await ConfirmPluginConfigurationDraftsAsync(decide))
        {
            return false;
        }
        var wasEnabled = WorkspaceTabs.IsEnabled;
        WorkspaceTabs.IsEnabled = false;
        try
        {
            // 先收集全部决定，再移除标签；后面的取消会保留前面选择不保存的内存副本。
            if (ag32PinPlanProject == projectDirectory && Ag32PinMapping.ExistingPlanner is { HasChanges: true })
            {
                var choice = MessageBox.Show(this, "AG32 图形引脚配置尚未保存。\n是否保存并生成约束后关闭？",
                    "未保存的引脚配置", MessageBoxButton.YesNoCancel, MessageBoxImage.None);
                if (choice == MessageBoxResult.Cancel)
                {
                    return false;
                }
                if (choice == MessageBoxResult.Yes)
                {
                    await SaveAg32PinPlanAsync(RequireProject(), CancellationToken.None, leavingProject: true);
                }
            }
            foreach (var session in retainEditorDrafts ? Array.Empty<EditorDocumentSession>() : editorDocuments.ToArray())
            {
                if (!await ConfirmEditorAsync(session, decide))
                {
                    return false;
                }
            }
            return true;
        }
        finally
        {
            WorkspaceTabs.IsEnabled = wasEnabled;
        }
    }

    private async Task CloseWorkspaceTabAsync(TabItem tab, Func<SourceDocument, MessageBoxResult>? decide = null)
    {
        if (tab == Ag32InterconnectTab || tab == Ag32ImportTab)
        {
            if (tab == Ag32ImportTab || await ConfirmAg32DraftAsync("关闭标签"))
            {
                CloseAg32Tab(tab);
            }
            return;
        }
        if (await ClosePluginDebugViewAsync(tab))
        {
            return;
        }
        if (tab.Tag is EditorDocumentSession session)
        {
            if (!editorDocuments.Contains(session) || !await ConfirmEditorAsync(session, decide))
            {
                return;
            }
            var selected = DocumentTabs(session).SelectedItem == tab;
            var index = editorDocuments.IndexOf(session);
            var neighbor = editorDocuments.Count > 1 ? editorDocuments[index > 0 ? index - 1 : 1].Tab : null;
            RemoveEditor(session);
            if (selected)
            {
                ShowDocument(neighbor ?? WelcomeTab);
            }
            // 显式关闭标签后的现场立即持久化，防止下次恢复重新出现已放弃的草稿。
            await editorCheckpointTask;
            await PersistEditorCheckpointAsync();
        }
        else
        {
            if (tab == SerialTab)
            {
                await SerialView.CloseSessionAsync();
            }
            if (tab == MicroPythonTab)
            {
                await MicroPythonPanel.StopAsync();
            }
            if (tab == SerialPlotTab)
            {
                await SerialPlotView.CloseSessionAsync();
            }
            if (tab == OpenOcdPlotTab)
            {
                await OpenOcdPlotPanel.CloseSessionAsync();
            }
            if (tab == buildHistoryTab)
            {
                buildHistoryView?.SetSnapshots([]);
            }
            var selected = WorkspaceTabs.SelectedItem == tab;
            tab.Visibility = Visibility.Collapsed;
            if (selected)
            {
                WorkspaceTabs.SelectedItem = editorDocuments.LastOrDefault()?.Tab ?? WorkspaceTabs.Items.OfType<TabItem>().FirstOrDefault(item => item.Visibility == Visibility.Visible);
            }
        }
    }
    private void RemoveEditor(EditorDocumentSession session, bool clearing = false)
    {
        projectChangeSession?.UntrackPath(session.Source.RelativePath);
        services.Intelligence.InvalidateDiagnostics();
        QueuePluginDocumentEvent("document.closed", session);
        var wasChanging = changingEditor;
        changingEditor = true;
        try
        {
            if (activeEditor == session)
            {
                CloseCodeAssistance();
                editorViewRevision++;
                session.Tab.Content = null;
                activeEditor = null;
                UpdateBreakpointCommands();
                BindMarkdown();
                sourceFolding!.SetDocument(null);
                SourceEditor.IsReadOnly = true;
                RefreshDiagnosticMarkers();
            }
            if (session.Changed is not null)
            {
                session.Buffer.TextChanged -= session.Changed;
            }
            editorDocuments.Remove(session);
            session.Tab.Content = null;
            DocumentTabs(session).Items.Remove(session.Tab);
            if (mirroredSession == session)
            {
                DetachSplitMirror();
            }
            if (clearing)
            {
                return;
            }
            UpdateSplitVisibility();
            if (session.HasDuplicateName)
            {
                UpdateMatchingHeaders(session);
            }
        }
        finally
        {
            changingEditor = wasChanging;
        }
        var selected = (DocumentTabs(session).SelectedItem as TabItem)?.Tag as EditorDocumentSession
            ?? (WorkspaceTabs.SelectedItem as TabItem)?.Tag as EditorDocumentSession
            ?? (secondaryTabs?.SelectedItem as TabItem)?.Tag as EditorDocumentSession;
        if (!changingEditor && activeEditor is null && selected is not null)
        {
            ActivateEditor(selected);
        }
        RefreshSplitMirror();
        RefreshDiagnosticMarkers();
        QueueLiveDiagnostics();
    }
    private void ClearEditorDocuments()
    {
        ClearBuildDiagnostics();
        CancelSymbolRequests();
        navigationBack.Clear();
        navigationForward.Clear();
        changingEditor = true;
        try
        {
            foreach (var session in editorDocuments.ToArray())
            {
                RemoveEditor(session, clearing: true);
            }
        }
        finally
        {
            changingEditor = false;
            UpdateSplitVisibility();
            RefreshSplitMirror();
            RefreshDiagnosticMarkers();
            QueueLiveDiagnostics();
        }
    }
    private async void CloseDocument_Click(object sender, RoutedEventArgs e)
    {
        if ((activeEditor is not null && SourceEditor.IsKeyboardFocusWithin ? activeEditor.Tab : WorkspaceTabs.SelectedItem) is TabItem tab)
        {
            await RunAsync(_ => CloseWorkspaceTabAsync(tab));
        }
    }
    private void CycleEditor(bool backwards)
    {
        if (editorDocuments.Count == 0)
        {
            return;
        }
        var index = activeEditor is null ? -1 : editorDocuments.IndexOf(activeEditor);
        var next = index < 0 ? (backwards ? editorDocuments.Count - 1 : 0) : (index + (backwards ? -1 : 1) + editorDocuments.Count) % editorDocuments.Count;
        ShowDocument(editorDocuments[next].Tab);
    }
}
