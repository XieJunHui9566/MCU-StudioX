namespace StudioX.Desktop;

using System.Diagnostics;
using System.Windows.Threading;
using StudioX.Application.Editing;
using StudioX.Engine;

public partial class MainWindow
{
    private readonly DispatcherTimer editorCheckpointTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private Task editorCheckpointTask = Task.CompletedTask;
    private EditorWorkspaceSnapshot? lastEditorCheckpoint;
    private bool editorPersistenceEnabled;
    private bool restoringEditorSession;
    private bool recoveryPending;
    private string? lastCheckpointError;

    private void InitializeEditorRecovery()
    {
        editorCheckpointTimer.Tick += (_, _) => QueueEditorCheckpoint();
        editorCheckpointTimer.Start();
    }

    private EditorWorkspaceSnapshot CaptureEditorWorkspace()
    {
        CaptureEditorView();
        return new(1, projectDirectory, activeEditor?.Source.RelativePath,
            editorDocuments.Where(e => !Path.IsPathRooted(e.Source.RelativePath)).Select(e => new StoredEditorDocument(
                e.Source.RelativePath, e.IsDirty ? e.Buffer.Text : null, e.IsDirty ? e.Source.Text : null, e.Source.DiskHash,
                e.Source.Encoding.CodePage, e.Source.Encoding.GetPreamble().Length > 0, e.Source.IsReadOnly,
                e.CaretOffset, e.SelectionStart, e.SelectionLength, e.VerticalOffset, e.HorizontalOffset, e.Group, DocumentTabs(e).SelectedItem == e.Tab)).ToArray(), DateTimeOffset.UtcNow);
    }

    private void QueueEditorCheckpoint()
    {
        if (!editorPersistenceEnabled || restoringEditorSession || closing || !editorCheckpointTask.IsCompleted || recoveryPending && projectDirectory is null)
        {
            return;
        }
        editorCheckpointTask = SaveEditorCheckpointWithReportAsync();
    }
    private async Task SaveEditorCheckpointWithReportAsync()
    {
        try
        {
            await PersistEditorCheckpointAsync();
            lastCheckpointError = null;
        }
        catch (Exception ex)
        {
            if (lastCheckpointError != ex.Message)
            {
                Log("编辑草稿备份失败：" + ex);
                lastCheckpointError = ex.Message;
            }
            Status.Text = "编辑草稿尚未备份：" + ex.Message;
        }
    }
    private async Task PersistEditorCheckpointAsync()
    {
        if (!editorPersistenceEnabled || restoringEditorSession || recoveryPending && projectDirectory is null)
        {
            return;
        }
        var snapshot = CaptureEditorWorkspace();
        if (lastEditorCheckpoint is { } previous && previous.Project == snapshot.Project && previous.ActivePath == snapshot.ActivePath && previous.Documents.SequenceEqual(snapshot.Documents))
        {
            return;
        }
        await services.EditorSessions.SaveAsync(snapshot);
        lastEditorCheckpoint = snapshot;
    }

    public Task RestoreLastEditorSessionAsync() => RunAsync(async token =>
    {
        if (!editorPersistenceEnabled || projectDirectory is not null)
        {
            return;
        }
        restoringEditorSession = true;
        try
        {
            var snapshot = await Task.Run(() => services.EditorSessions.ClaimLatestAsync(token), token);
            if (snapshot?.Project is null)
            {
                return;
            }
            recoveryPending = true;
            if (await SkipMissingEditorProjectAsync(snapshot.Project, token))
            {
                return;
            }
            try
            {
                Status.Text = "正在恢复编辑现场…";
                await OpenProjectAsync(snapshot.Project, token, recovery: snapshot);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // 工程可能在检查后被删除；其它缺失文件仍保留原始错误，不当成正常空状态。
                if (projectDirectory is not null || !await SkipMissingEditorProjectAsync(snapshot.Project, token))
                {
                    throw;
                }
                return;
            }
        }
        finally
        {
            restoringEditorSession = false;
        }
    });

    private sealed record RestoredTab(EditorDocumentSession.Prepared Document, StoredEditorDocument View, string? Notice);
    private sealed record PreparedEditors(EditorDocumentSession.Prepared? Entry, IReadOnlyList<RestoredTab> Restored);

    private async Task<PreparedEditors> PrepareEditorsAsync(string directory, ProjectManifest project,
        EditorWorkspaceSnapshot? recovery, Thread owner, CancellationToken token)
    {
        if (recovery is null)
        {
            // 官方 SDK 示例可能沿用原文件名和目录，旧工程继续使用默认入口。
            var path = project.EntryFile ?? (project.Kind == ProjectKind.CubeMx ? "Core/Src/main.c" : "src/main.c");
            if (!services.Files.FileExists(directory, path))
            {
                return new(null, []);
            }
            var source = await services.Files.ReadAsync(directory, path, token);
            return new(new(source, owner, token: token), []);
        }
        var documents = await services.EditorSessions.RestoreDocumentsAsync(recovery, token);
        var restored = new List<RestoredTab>(documents.Count);
        foreach (var document in documents)
        {
            token.ThrowIfCancellationRequested();
            restored.Add(new(new(document.Source, owner, document.Text, token), document.View, document.Notice));
        }
        return new(null, restored);
    }

    private async Task RestoreEditorTabsAsync(EditorWorkspaceSnapshot snapshot, IReadOnlyList<RestoredTab> tabs)
    {
        // 全部正文已准备妥当，挂入时只创建最终分栏和选中项，不逐一激活标签或回放输入事件。
        // 从这里开始即使用户取消后续索引，也必须先完成全部草稿的交接。
        var primary = 0;
        var visible = new EditorDocumentSession?[2];
        var batch = Stopwatch.StartNew();
        var wasEnabled = editorGroups!.IsEnabled;
        editorGroups.IsEnabled = false;
        changingEditor = true;
        try
        {
            foreach (var tab in tabs)
            {
                var view = tab.View;
                var length = tab.Document.Buffer.TextLength;
                var start = Math.Clamp(view.SelectionStart, 0, length);
                var editor = new EditorDocumentSession(tab.Document)
                {
                    Group = view.Group == 1 ? 1 : 0,
                    CaretOffset = Math.Clamp(view.Caret, 0, length),
                    SelectionStart = start,
                    SelectionLength = Math.Clamp(view.SelectionLength, 0, length - start),
                    VerticalOffset = double.IsFinite(view.Vertical) ? Math.Max(0, view.Vertical) : 0,
                    HorizontalOffset = double.IsFinite(view.Horizontal) ? Math.Max(0, view.Horizontal) : 0
                };
                if (editor.Group == 0)
                {
                    primary++;
                }
                AddEditor(editor, primary);
                if (visible[editor.Group] is null || view.Selected)
                {
                    visible[editor.Group] = editor;
                }
                if (batch.ElapsedMilliseconds >= 8)
                {
                    await Dispatcher.InvokeAsync(static () =>
                    {
                    }, DispatcherPriority.Background);
                    batch.Restart();
                }
            }
            UpdateEditorHeaders();
            foreach (var editor in visible)
            {
                if (editor is not null)
                {
                    DocumentTabs(editor).SelectedItem = editor.Tab;
                }
            }
            UpdateSplitVisibility();
        }
        finally
        {
            changingEditor = false;
            editorGroups.IsEnabled = wasEnabled;
        }
        var selected = FindEditor(snapshot.ActivePath ?? "") ?? editorDocuments.FirstOrDefault();
        ShowDocument(selected?.Tab ?? WelcomeTab);
        services.EditorSessions.CompleteRecovery();
        recoveryPending = false;
        restoringEditorSession = false;
        foreach (var tab in tabs)
        {
            if (tab.Notice is not null)
            {
                Log(tab.Notice);
            }
        }
        Status.Text = $"已恢复 {tabs.Count} 个标签，其中 {editorDocuments.Count(e => e.IsDirty)} 个保留未保存内容" +
            (tabs.Any(d => d.Notice is not null) ? "；磁盘差异说明见构建日志。" : "。");
        Log(Status.Text);
    }

    private async Task<bool> SkipMissingEditorProjectAsync(string directory, CancellationToken token)
    {
        if (!await services.RecentProjects.RemoveIfMissingLocalAsync(directory, token))
        {
            return false;
        }
        var archive = await services.EditorSessions.ArchiveUnavailableRecoveryAsync(token);
        recoveryPending = false;
        await RefreshRecentAsync(token);
        ShowDocument(WelcomeTab);
        Status.Text = "就绪";
        Log("上次工程已删除，已回到开始页；编辑现场保留于：" + archive);
        return true;
    }
}
