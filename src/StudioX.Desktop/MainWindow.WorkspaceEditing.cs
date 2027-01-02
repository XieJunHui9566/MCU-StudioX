namespace StudioX.Desktop;

using System.Windows;
using StudioX.Application.Editing;
using StudioX.Foundation;

public partial class MainWindow
{
    private string? workspaceEditProject;
    private CancellationTokenSource? workspaceSearchCancellation;
    private Task workspaceSearchTask = Task.CompletedTask;
    private IReadOnlyList<WorkspaceFileChange> workspaceUndo = [];
    private bool workspaceUndoFromReview;
    private WorkspaceBufferSnapshot[] CaptureWorkspaceBuffers() => editorDocuments.Where(e => !Path.IsPathRooted(e.Source.RelativePath))
        .Select(e => new WorkspaceBufferSnapshot(e.Source, e.Buffer.Text)).ToArray();

    private void InitializeWorkspaceEditing()
    {
        WorkspaceSearch.SearchRequested = immediate => workspaceSearchTask = SearchWorkspaceAsync(immediate);
        WorkspaceSearch.HideRequested = HideProjectPanel;
        WorkspaceSearch.ApplyRequested = () => _ = RunAsync(token => ApplyWorkspaceChangesAsync(token));
        EditReview.ApplyRequested = () => _ = RunAsync(token => ApplyWorkspaceChangesAsync(token, review: true));
        WorkspaceSearch.UndoRequested = EditReview.UndoRequested = () => _ = RunAsync(_ => UndoWorkspaceChangesAsync());
        WorkspaceSearch.NavigateRequested = (change, match) => _ = RunAsync(token => NavigateMatchAsync(change, match.Start, match.Length, token));
        EditReview.NavigateRequested = (change, offset) => _ = RunAsync(token => NavigateMatchAsync(change, offset, 0, token, review: true));
        CommandBindings.Add(new(SourceCommands.WorkspaceFind, (_, _) => ShowWorkspaceSearch(false), (_, e) => e.CanExecute = projectDirectory is not null && !closing));
        CommandBindings.Add(new(SourceCommands.WorkspaceReplace, (_, _) => ShowWorkspaceSearch(true), (_, e) => e.CanExecute = projectDirectory is not null && !closing));
        CommandBindings.Add(new(SourceCommands.RenameSymbol, (_, _) => QueueRenameSymbol(), (_, e) => e.CanExecute = CanEditSource && !IsPythonDocument && !IsVerilogDocument && NavigationReady && CanNavigateCode));
    }

    private void ShowWorkspaceSearch(bool replace, bool useSelection = true)
    {
        if (projectDirectory is null)
        {
            return;
        }
        // 侧栏打开后源码标签仍然活动。在查找框内切换替换模式时，保留已输入的查询。
        var useEditorSelection = useSelection && CanFindSource && (!WorkspaceSearch.IsVisible || SourceEditor.IsKeyboardFocusWithin);
        var selected = useEditorSelection && SourceEditor.SelectionLength is > 0 and < 512 && !SourceEditor.SelectedText.Contains('\n')
            ? SourceEditor.SelectedText : null;
        ShowLeftPanel(search: true);
        WorkspaceSearch.BeginSearch(selected, replace);
    }

    private async Task NavigateMatchAsync(WorkspaceFileChange change, int offset, int length, CancellationToken token, bool review = false)
    {
        if (projectDirectory != workspaceEditProject)
        {
            return;
        }
        await OpenSourceAsync(change.Path, token);
        if (activeEditor?.Buffer.Text != change.Before)
        {
            if (review)
            {
                Status.Text = EditReview.Status.Text = "修改预览已过期，请重新生成。";
            }
            else
            {
                Status.Text = WorkspaceSearch.Status.Text = "匹配结果已过期，请重新查找。";
            }
            return;
        }
        ShowMarkdownSourceForNavigation();
        SourceEditor.Select(offset, length);
        var location = SourceEditor.Document.GetLocation(offset);
        SourceEditor.ScrollTo(location.Line, location.Column);
    }

    // 输入时取消上次扫描。搜索只读快照，独立于编译和下载的全局操作状态。
    private async Task SearchWorkspaceAsync(bool immediate)
    {
        workspaceSearchCancellation?.Cancel();
        if (projectDirectory is not { } project || closing || WorkspaceSearch.Pattern.Text.Length == 0)
        {
            WorkspaceSearch.SetResult([], "");
            return;
        }
        using var request = new CancellationTokenSource();
        workspaceSearchCancellation = request;
        var token = request.Token;
        WorkspaceSearch.SetResult([], "正在查找…");
        try
        {
            if (!immediate)
            {
                await Task.Delay(300, token);
            }
            token.ThrowIfCancellationRequested();
            var replace = WorkspaceSearch.IsReplacing;
            var result = await services.WorkspaceEdits.SearchAsync(project, WorkspaceSearch.Options,
                replace ? WorkspaceSearch.Replacement.Text : null, WorkspaceSearch.Include.Text, WorkspaceSearch.Exclude.Text,
                WorkspaceSearch.IncludeDevice.IsChecked == true, CaptureWorkspaceBuffers(), token);
            if (token.IsCancellationRequested || project != projectDirectory || closing)
            {
                return;
            }
            workspaceEditProject = project;
            var summary = result.Files.Count == 0 ? "未找到匹配项" :
                $"{result.Files.Count} 个文件，{result.Files.Sum(f => f.Matches.Count)} 处匹配";
            if (replace && result.Files.Count > 0)
            {
                summary = "替换预览 · " + summary;
            }
            if (result.Notices.Count > 0)
            {
                summary += $" · {result.Notices.Count} 条跳过说明见构建日志";
            }
            WorkspaceSearch.SetResult(result.Files, summary, replace);
            foreach (var notice in result.Notices)
            {
                Log(notice);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || project != projectDirectory || closing)
            {
                return;
            }
            WorkspaceSearch.SetResult([], ex is StudioXException error ? $"{error.Code} · {error.Message}" : ex.Message);
            Log(ex.ToString());
        }
        finally
        {
            if (workspaceSearchCancellation == request)
            {
                workspaceSearchCancellation = null;
            }
        }
    }

    private async Task ApplyWorkspaceChangesAsync(CancellationToken token, bool review = false)
    {
        var project = RequireProject();
        if (project != workspaceEditProject || services.Debugger.IsActive)
        {
            throw new StudioXException("WORKSPACE_EDIT_STATE", "工程已切换或正在调试，无法应用修改。");
        }
        var changes = review ? EditReview.SelectedChanges : WorkspaceSearch.SelectedChanges;
        if (changes.Count == 0)
        {
            return;
        }
        var captured = CaptureWorkspaceBuffers();
        foreach (var change in changes)
        {
            await services.LocalHistory.CaptureAsync(project, change.Path, change.Before, "批量修改前", token);
        }
        await services.WorkspaceEdits.ValidateAsync(project, changes, captured, token);
        token.ThrowIfCancellationRequested();
        // 校验等待期间 UI 仍可接收输入；最后在同一 UI 调度段重新核对内存，随后整批应用。
        if (projectDirectory != project || !changes.SequenceEqual(review ? EditReview.SelectedChanges : WorkspaceSearch.SelectedChanges) ||
            captured.Any(b => FindEditor(b.Source.RelativePath)?.Buffer.Text != b.Text) ||
            changes.Any(c => FindEditor(c.Path) is { } opened && opened.Buffer.Text != c.Before))
        {
            throw new StudioXException("WORKSPACE_EDIT_STALE", "编辑内容在校验期间变化，请重新预览。");
        }
        var prepared = changes.Select(c => (Change: c, Editor: FindEditor(c.Path) ?? AddEditor(c.Source))).ToArray();
        foreach (var (change, editor) in prepared)
        {
            using (editor.Buffer.RunUpdate())
            {
                foreach (var edit in change.Matches.OrderByDescending(e => e.Start))
                {
                    editor.Buffer.Replace(edit.Start, edit.Length, edit.Replacement);
                }
            }
        }
        workspaceUndo = changes;
        workspaceUndoFromReview = review;
        UpdateWorkspaceChangeStatus(changes, $"已修改 {changes.Count} 个文件，Ctrl+Shift+S 保存。");
        QueueEditorCheckpoint();
    }

    private void UpdateWorkspaceChangeStatus(IReadOnlyList<WorkspaceFileChange> changes, string message)
    {
        // 侧栏与审阅页可以同时打开。整批撤销只属于最近一次应用的入口，不能把另一份预览标成已应用。
        var canUndo = workspaceUndo.Count > 0;
        WorkspaceSearch.Undo.Visibility = canUndo && !workspaceUndoFromReview ? Visibility.Visible : Visibility.Collapsed;
        EditReview.Undo.IsEnabled = canUndo && workspaceUndoFromReview;
        workspaceSearchCancellation?.Cancel();
        if (workspaceUndoFromReview)
        {
            if (WorkspaceSearch.Pattern.Text.Length > 0)

            {
                WorkspaceSearch.SetResult([], "工程内容已变化，请刷新查找结果。");
            }
            if (changes.SequenceEqual(EditReview.SelectedChanges))
            {
                EditReview.Apply.IsEnabled = false;
                EditReview.Status.Text = message;
                return;
            }
        }
        else
        {
            WorkspaceSearch.SetResult([], message);
        }
        if (EditReview.Apply.IsEnabled && EditReview.SelectedChanges.Any(c => FindEditor(c.Path) is { } editor && editor.Buffer.Text != c.Before))
        {
            EditReview.Apply.IsEnabled = false;
            EditReview.Status.Text = "修改预览已过期，请重新生成。";
        }
    }

    private Task UndoWorkspaceChangesAsync()
    {
        if (projectDirectory != workspaceEditProject || services.Debugger.IsActive || workspaceUndo.Any(c => FindEditor(c.Path)?.Buffer.Text != c.After))
        {
            throw new StudioXException("WORKSPACE_UNDO_STALE", "部分文件在批量修改后已继续编辑或关闭；请在相应文件使用 Ctrl+Z，未批量覆盖后续修改。");
        }
        foreach (var change in workspaceUndo)
        {
            var editor = FindEditor(change.Path)!;
            using (editor.Buffer.RunUpdate())
            {
                editor.Buffer.Replace(0, editor.Buffer.TextLength, change.Before);
            }
        }
        var reverted = workspaceUndo;
        workspaceUndo = [];
        UpdateWorkspaceChangeStatus(reverted, "已撤销本次批量修改，已保留原有草稿。");
        return Task.CompletedTask;
    }

    private void QueueRenameSymbol(int? at = null)
    {
        if (!CanNavigateCode || !NavigationReady || IsPythonDocument || IsVerilogDocument || activeDocument!.IsReadOnly || services.Debugger.IsActive)
        {
            return;
        }
        var text = SourceEditor.Text;
        var offset = Math.Clamp(at ?? SourceEditor.CaretOffset, 0, text.Length);
        var start = offset;
        var end = offset;
        while (start > 0 && IsIdentifier(text[start - 1]))
        {
            start--;
        }
        while (end < text.Length && IsIdentifier(text[end]))
        {
            end++;
        }
        if (start == end)
        {
            return;
        }
        var oldName = text[start..end];
        var dialog = new SymbolRenameDialog(oldName) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.NewName == oldName)
        {
            return;
        }
        var project = RequireProject();
        var path = activeDocument.RelativePath;
        var buffers = CaptureWorkspaceBuffers();
        _ = RunAsync(async token =>
        {
            var changes = await services.Intelligence.RenameAsync(path, text, start, oldName, dialog.NewName, buffers, token);
            if (project != projectDirectory)
            {
                return;
            }
            workspaceEditProject = project;
            EditReview.SetResult(changes, $"重命名 {oldName} → {dialog.NewName} · {changes.Count} 个文件 · 语义修改作为整体应用");
            ShowDocument(EditReviewTab);
        });
    }

    private void ClearWorkspaceEditing()
    {
        workspaceEditProject = null;
        workspaceUndo = [];
        workspaceSearchCancellation?.Cancel();
        WorkspaceSearch.Clear();
        EditReview.SetResult([], "");
        EditReview.Undo.IsEnabled = false;
        EditReviewTab.Visibility = Visibility.Collapsed;
        if (WorkspaceSearch.Visibility == Visibility.Visible)
        {
            if (ProjectPanel.Visibility == Visibility.Visible)
            {
                ShowLeftPanel(search: false);
            }
            else
            {
                WorkspaceSearch.Visibility = Visibility.Collapsed;
                LeftToolTabs.Visibility = Visibility.Visible;
            }
        }
    }
}
