namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using StudioX.Application.Editing;

public partial class MainWindow
{
    private const double EditorGroupMinimumWidth = 360;
    private const double EditorDividerSize = 5;
    private const double SideBySideWidth = EditorGroupMinimumWidth * 2 + EditorDividerSize;
    private TabControl? secondaryTabs;
    private Grid? editorGroups;
    private readonly GridSplitter editorDivider = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        ResizeBehavior = GridResizeBehavior.PreviousAndNext
    };
    private bool stackedEditors;
    private readonly SafeTextEditor mirrorEditor = new() { ShowLineNumbers = true, IsReadOnly = true, Padding = new(12), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private EditorDocumentSession? mirroredSession;
    private DispatcherOperation? restoreMirrorScroll;
    private double splitRatio = .5;
    private bool movingEditor;
    private EditorDocumentSession? dragCandidate;
    private Point dragStart;
    private TabControl DocumentTabs(EditorDocumentSession session) => session.Group == 1 && secondaryTabs is not null ? secondaryTabs : WorkspaceTabs;
    private bool IsActiveSourceTab => activeEditor is { } session && DocumentTabs(session).SelectedItem == session.Tab;

    private void InitializeSplitEditors()
    {
        var parent = (Grid)WorkspaceTabs.Parent;
        var row = Grid.GetRow(WorkspaceTabs);
        var column = Grid.GetColumn(WorkspaceTabs);
        parent.Children.Remove(WorkspaceTabs);
        editorGroups = new Grid();
        Grid.SetRow(editorGroups, row);
        Grid.SetColumn(editorGroups, column);
        editorGroups.ColumnDefinitions.Add(new());
        editorGroups.ColumnDefinitions.Add(new()
        {
            Width = new(0)
        });
        editorGroups.ColumnDefinitions.Add(new()
        {
            Width = new(0)
        });
        editorGroups.RowDefinitions.Add(new());
        editorGroups.RowDefinitions.Add(new()
        {
            Height = new(0)
        });
        editorGroups.RowDefinitions.Add(new()
        {
            Height = new(0)
        });
        editorGroups.Children.Add(WorkspaceTabs);
        editorDivider.SetResourceReference(StyleProperty, "PaneSplitter");
        editorDivider.Visibility = Visibility.Collapsed;
        editorDivider.DragCompleted += (_, _) => SaveEditorRatio();
        editorDivider.KeyUp += (_, _) => SaveEditorRatio();
        editorGroups.Children.Add(editorDivider);
        secondaryTabs = new TabControl { Visibility = Visibility.Collapsed, AllowDrop = true };
        secondaryTabs.SetResourceReference(StyleProperty, "WorkspaceTabControl");
        Grid.SetColumn(secondaryTabs, 2);
        editorGroups.Children.Add(secondaryTabs);
        parent.Children.Add(editorGroups);
        InitializeBuildAssemblyPane(editorGroups);
        buildAssemblyLayout!.SizeChanged += (_, _) => FitEditorGroups();
        buildAssembly.SizeChanged += (_, _) => FitEditorGroups();
        secondaryTabs.SelectionChanged += WorkspaceTabs_SelectionChanged;
        mirrorEditor.SetResourceReference(BackgroundProperty, "EditorSurface");
        mirrorEditor.SetResourceReference(ForegroundProperty, "Text");
        mirrorFolding = new(mirrorEditor, error => Log("分栏代码折叠：" + error));
        mirrorEditor.PreviewMouseDown += (_, e) =>
        {
            if (mirroredSession is not { } session || movingEditor)
            {
                return;
            }
            var position = mirrorEditor.GetPositionFromPoint(e.GetPosition(mirrorEditor));
            var offset = position is null ? session.CaretOffset : session.Buffer.GetOffset(position.Value.Location);
            e.Handled = true;
            ShowDocument(session.Tab);
            ShowMarkdownSourceForNavigation();
            SourceEditor.CaretOffset = Math.Clamp(offset, 0, session.Buffer.TextLength);
            SourceEditor.Focus();
        };
        mirrorEditor.GotKeyboardFocus += (_, _) =>
        {
            if (!movingEditor && mirroredSession is { } session)
            {
                ShowDocument(session.Tab);
            }
        };
        WorkspaceTabs.AllowDrop = true;
        WorkspaceTabs.PreviewDrop += (_, e) => DropEditor(e, 0);
        secondaryTabs.PreviewDrop += (_, e) => DropEditor(e, 1);
        void DragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetData("StudioX.EditorTab") is EditorDocumentSession session && editorDocuments.Contains(session))
            {
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
            }
        }
        WorkspaceTabs.PreviewDragOver += DragOver;
        secondaryTabs.PreviewDragOver += DragOver;
        PreviewMouseLeftButtonUp += (_, _) => dragCandidate = null;
        PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                dragCandidate = null;
                return;
            }
            if (dragCandidate is not { } session || Math.Abs(e.GetPosition(this).X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(e.GetPosition(this).Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }
            dragCandidate = null;
            DragDrop.DoDragDrop(session.Tab, new DataObject("StudioX.EditorTab", session), DragDropEffects.Move);
        };
    }
    private void AttachEditorDrag(TabItem tab)
    {
        tab.PreviewMouseLeftButtonDown += (_, e) =>
        {
            // 仅标签头触发拖动，不把编辑器中的文字选区当成标签移动。
            var point = e.GetPosition(tab);
            if (tab.Tag is not EditorDocumentSession session)
            {
                return;
            }
            if (point.Y < 0 || point.Y > tab.ActualHeight)
            {
                return;
            }
            dragStart = e.GetPosition(this);
            dragCandidate = session;
        };
    }
    private void DropEditor(DragEventArgs e, int group)
    {
        if (e.Data.GetData("StudioX.EditorTab") is not EditorDocumentSession session || !editorDocuments.Contains(session))
        {
            return;
        }
        var hit = e.OriginalSource as DependencyObject;
        while (hit is not null && hit is not TabItem)
        {
            hit = hit is Visual ? VisualTreeHelper.GetParent(hit) : LogicalTreeHelper.GetParent(hit);
        }
        var before = (hit as TabItem)?.Tag as EditorDocumentSession;
        MoveEditorGroup(session, group, before);
        e.Handled = true;
    }
    private void MoveEditorGroup(EditorDocumentSession session, int group, EditorDocumentSession? before = null)
    {
        if (secondaryTabs is null || movingEditor)
        {
            return;
        }
        CaptureEditorView();
        movingEditor = true;
        changingEditor = true;
        try
        {
            DocumentTabs(session).Items.Remove(session.Tab);
            session.Group = group == 1 ? 1 : 0;
            editorDocuments.Remove(session);
            var index = before is not null && editorDocuments.Contains(before) ? editorDocuments.IndexOf(before) : editorDocuments.Count;
            editorDocuments.Insert(index, session);
            var target = DocumentTabs(session);
            if (before is not null && before.Group == session.Group && target.Items.Contains(before.Tab))
            {
                target.Items.Insert(target.Items.IndexOf(before.Tab), session.Tab);
            }
            else
            {
                target.Items.Add(session.Tab);
            }
            target.SelectedItem = session.Tab;
            UpdateSplitVisibility();
        }
        finally
        {
            changingEditor = false;
            movingEditor = false;
        }
        ShowDocument(session.Tab);
        QueueEditorCheckpoint();
    }
    private void MergeEditorGroups()
    {
        foreach (var session in editorDocuments.Where(e => e.Group == 1).ToArray())
        {
            MoveEditorGroup(session, 0);
        }
        UpdateSplitVisibility();
    }
    private void UpdateSplitVisibility()
    {
        if (secondaryTabs is null || editorGroups is null)
        {
            return;
        }
        var show = secondaryTabs.Items.Count > 0;
        if (show == (secondaryTabs.Visibility == Visibility.Visible))
        {
            return;
        }
        secondaryTabs.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        editorDivider.Visibility = secondaryTabs.Visibility;
        FitEditorGroups(reset: true);
    }

    // 两侧面板和汇编视图都会挤占文档区。按文档实际空间换向，不移动标签或重建编辑器。
    private void FitEditorGroups(bool reset = false)
    {
        if (editorGroups is null || secondaryTabs is null || buildAssemblyLayout is null)
        {
            return;
        }
        var split = secondaryTabs.Visibility == Visibility.Visible;
        // 必须看父级分给编辑器的宽度。子网格受两栏 MinWidth 影响，缩窗后可能已经被裁剪。
        var stacked = split && buildAssemblyLayout.ColumnDefinitions[0].ActualWidth < SideBySideWidth;
        var rows = editorGroups.RowDefinitions;
        var cols = editorGroups.ColumnDefinitions;
        if (reset || stacked != stackedEditors)
        {
            stackedEditors = stacked;
            var sideBySide = split && !stacked;
            Grid.SetColumn(editorDivider, stacked ? 0 : 1);
            Grid.SetRow(editorDivider, stacked ? 1 : 0);
            Grid.SetColumn(secondaryTabs, stacked ? 0 : 2);
            Grid.SetRow(secondaryTabs, stacked ? 2 : 0);
            editorDivider.ResizeDirection = stacked ? GridResizeDirection.Rows : GridResizeDirection.Columns;
            cols[0].MinWidth = cols[2].MinWidth = sideBySide ? EditorGroupMinimumWidth : 0;
            cols[0].Width = new(sideBySide ? splitRatio : 1, GridUnitType.Star);
            cols[1].Width = new(sideBySide ? EditorDividerSize : 0);
            cols[2].Width = sideBySide ? new(1 - splitRatio, GridUnitType.Star) : new(0);
            rows[0].Height = new(1, GridUnitType.Star);
            rows[1].Height = new(stacked ? EditorDividerSize : 0);
            rows[2].Height = stacked ? new(1, GridUnitType.Star) : new(0);
            FitWorkbenchPanes();
        }
        if (!stacked)
        {
            rows[0].MinHeight = rows[2].MinHeight = 0;
            return;
        }
        // 活动组有命令栏和状态栏，极矮窗口中先为两组各留出可阅读的正文。
        var available = Math.Max(0, buildAssemblyLayout.ActualHeight - EditorDividerSize);
        var activeMin = Math.Min(190, Math.Floor(available * .62));
        var otherMin = Math.Min(130, available - activeMin);
        rows[0].MinHeight = activeEditor?.Group == 1 ? otherMin : activeMin;
        rows[2].MinHeight = activeEditor?.Group == 1 ? activeMin : otherMin;
    }

    private void SaveEditorRatio()
    {
        if (stackedEditors || secondaryTabs?.Visibility != Visibility.Visible || editorGroups is null)
        {
            return;
        }
        var columns = editorGroups.ColumnDefinitions;
        var total = columns[0].ActualWidth + columns[2].ActualWidth;
        if (total > 0)
        {
            splitRatio = Math.Clamp(columns[0].ActualWidth / total, .2, .8);
        }
    }
    private void DetachSplitMirror()
    {
        if (mirroredSession is not { } previous)
        {
            return;
        }
        // 在另一组的视图被卸下之前保存实际阅读位置。未完成首次布局时仍以会话记录为准。
        if (restoreMirrorScroll is { Status: DispatcherOperationStatus.Pending })
        {
            restoreMirrorScroll.Abort();
        }
        else if (mirrorEditor.Document == previous.Buffer)
        {
            previous.VerticalOffset = mirrorEditor.VerticalOffset;
            previous.HorizontalOffset = mirrorEditor.HorizontalOffset;
        }
        restoreMirrorScroll = null;
        mirroredSession = null;
        if (ReferenceEquals(previous.Tab.Content, mirrorEditor))
        {
            previous.Tab.Content = null;
        }
        mirrorFolding!.SetDocument(null);
    }

    private void RefreshSplitMirror()
    {
        if (secondaryTabs is null || movingEditor)
        {
            return;
        }
        var other = activeEditor?.Group == 1 ? WorkspaceTabs : secondaryTabs;
        var candidate = (other.SelectedItem as TabItem)?.Tag as EditorDocumentSession;
        if (candidate == activeEditor)
        {
            candidate = null;
        }
        if (candidate == mirroredSession)
        {
            return;
        }
        DetachSplitMirror();
        if (candidate is null)
        {
            RefreshInactiveCode();
            return;
        }
        mirroredSession = candidate;
        mirrorFolding!.SetDocument(candidate);
        ApplyMirrorAppearance();
        RefreshInactiveCode();
        candidate.Tab.Content = mirrorEditor;
        mirrorEditor.CaretOffset = Math.Clamp(candidate.CaretOffset, 0, candidate.Buffer.TextLength);
        restoreMirrorScroll = Dispatcher.BeginInvoke(() =>
        {
            if (mirroredSession == candidate)
            {
                mirrorEditor.ScrollToVerticalOffset(candidate.VerticalOffset);
                mirrorEditor.ScrollToHorizontalOffset(candidate.HorizontalOffset);
            }
        }, DispatcherPriority.Loaded);
    }

    private void ApplyMirrorAppearance()
    {
        if (mirroredSession is not { } candidate)
        {
            return;
        }
        mirrorEditor.FontFamily = SourceEditor.FontFamily;
        mirrorEditor.FontSize = SourceEditor.FontSize;
        mirrorEditor.FontWeight = SourceEditor.FontWeight;
        mirrorEditor.FontStyle = SourceEditor.FontStyle;
        var language = CodeLanguage.ForFile(candidate.Source.RelativePath);
        EditorLigatures.Apply(mirrorEditor, language);
        try
        {
            mirrorEditor.SyntaxHighlighting = CodeLanguage.Get(language, darkEditor);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            mirrorEditor.SyntaxHighlighting = null;
            ReportHighlightingFailure(language, ex);
        }
    }
    private WorkbenchLayout CaptureWorkbenchLayout()
    {
        return new(WindowState == WindowState.Normal ? ActualWidth : RestoreBounds.Width, WindowState == WindowState.Normal ? ActualHeight : RestoreBounds.Height,
            WindowState == WindowState.Maximized, LeftToolTabs.IsVisible ? ProjectColumn.Width.Value : savedProjectWidth,
            BottomPanel.Visibility == Visibility.Visible ? BottomRow.Height.Value : savedBottomHeight, splitRatio,
            ProjectPanel.Visibility == Visibility.Visible, BottomPanel.Visibility == Visibility.Visible, outlinePreferred);
    }
    private async Task LoadWorkbenchLayoutAsync()
    {
        var layout = await services.WorkbenchLayout.LoadAsync();
        Width = Math.Min(layout.Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(layout.Height, SystemParameters.WorkArea.Height);
        if (layout.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
        savedProjectWidth = layout.ProjectWidth;
        savedBottomHeight = layout.BottomHeight;
        splitRatio = layout.SplitRatio;
        outlinePreferred = layout.OutlineVisible;
        SetOutlineVisible(outlinePreferred && EditorSurface.ActualWidth >= 650, false);
        ProjectPanel.Visibility = layout.ProjectVisible ? Visibility.Visible : Visibility.Collapsed;
        ProjectColumn.Width = new(layout.ProjectVisible ? layout.ProjectWidth : 0);
        ProjectSplitterColumn.Width = new(layout.ProjectVisible ? 4 : 0);
        BottomPanel.Visibility = layout.BottomVisible ? Visibility.Visible : Visibility.Collapsed;
        BottomRow.Height = new(layout.BottomVisible ? layout.BottomHeight : 0);
        FitWorkbenchPanes();
    }
}
