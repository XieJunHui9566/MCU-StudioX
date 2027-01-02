namespace StudioX.Desktop;

using System.Windows;
using StudioX.Foundation;

public partial class MainWindow
{
    // 维护操作与编译、调试互斥。自动启动路径不替换有待核对差异的恢复点。
    private async Task<bool> ProtectGraphicalLaunchAsync(string root, CancellationToken token)
    {
        try
        {
            Status.Text = "正在核对再生成恢复点…";
            using var lease = services.Builds.AcquireMaintenance(token);
            var snapshots = services.GraphicalProjects.Snapshots;
            var report = await snapshots.CaptureAsync(root, token);
            if (report.Changes.Count > 0)
            {
                var decision = MessageBox.Show(this,
                    $"上次恢复点之后有 {report.Changes.Count} 个文件已变化，{report.AtRisk} 个用户区待核对。\n\n" +
                    "选「是」用当前磁盘内容替换恢复点，旧恢复点将丢失。\n选「否」保留旧恢复点并继续。\n选「取消」返回工程。",
                    "更新再生成恢复点？", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
                if (decision == MessageBoxResult.Cancel)
                {
                    return false;
                }
                if (decision == MessageBoxResult.Yes)
                {
                    report = await snapshots.CaptureAsync(root, token, report.Id);
                }
            }
            graphicalRead?.Cancel();
            IndicateGraphicalChanges(report);
            Log($"再生成恢复点 {report.Created.ToLocalTime():g}，已保护 {report.Files} 个文件。可在「Git 图谱 → 快照与恢复」核对变化。");
            if (report.GitWarning != null)
            {
                Log(report.GitWarning);
            }
            foreach (var warning in report.Warnings)
            {
                Log(warning);
            }
            if (report.Warnings.Count == 0)
            {
                return true;
            }
            return MessageBox.Show(this, string.Join("\n", report.Warnings.Take(3)) + "\n部分文件未受保护，仍要打开吗？",
                "再生成保护", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or StudioXException { Code: "GRAPHICAL_SNAPSHOT" })
        {
            Log("建立再生成恢复点失败。" + error);
            return MessageBox.Show(this, error.Message + "\n本次无法建立完整恢复点。请先备份工程，仍要打开吗？",
                "再生成保护", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
        }
    }

    private async Task CaptureGraphicalAsync(GitSnapshotView view, CancellationToken token)
    {
        EnsureNoActiveDebug();
        var root = RequireProject();
        if (editorDocuments.Any(e => e.IsDirty))

        {
            throw new StudioXException("GRAPHICAL_DIRTY", "请先保存或处理未保存的编辑内容，再建立恢复点。");
        }
        var previous = view.Report;
        if (previous != null && MessageBox.Show(this,
            "用当前磁盘文件替换上次恢复点？旧恢复点将丢失，请先确认需要保留的用户代码已经恢复。",
            "更新再生成恢复点", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
        {
            return;
        }
        using (services.Builds.AcquireMaintenance(token))

        {
            await services.GraphicalProjects.Snapshots.CaptureAsync(root, token, previous?.Id);
        }
        await RefreshGitSnapshotsAsync(view, token);
    }

    private async Task PreviewGraphicalAsync(GitSnapshotView view, bool merge, CancellationToken token)
    {
        if (view.IsStale || view.Report is not { } review || view.SelectedChange is not { } change)
        {
            return;
        }
        var root = RequireProject();
        var editor = merge ? FindEditor(change.Path) : null;
        var version = editor?.Buffer.Version;
        if (merge && editor?.IsDirty != true)

        {
            throw new StudioXException("GRAPHICAL_DRAFT", "此文件没有未保存的草稿，可直接预览恢复。");
        }
        var region = merge ? null : view.SelectedRegion;
        view.ResetPreview();
        var preview = await services.GraphicalProjects.Snapshots.PreviewAsync(root, change.Path, token,
            region, editor?.Buffer.Text, editor?.Source.Text, review);
        if (editor != null && (editor.Buffer.Version != version || FindEditor(change.Path) != editor))
        {
            throw StaleReview();
        }
        if (view.IsStale || view.Report != review || view.SelectedChange != change || view != GitSnapshotsHost.Content ||
            !merge && view.SelectedRegion != region)
        {
            return;
        }
        view.DisplayPreview(preview, editor, version);
    }

    private static StudioXException StaleReview() => new("GRAPHICAL_CHANGED", "文件、草稿或工程状态已变化，请刷新后重新预览。");

    private async Task ApplyGraphicalAsync(GitSnapshotView view, CancellationToken token)
    {
        EnsureNoActiveDebug();
        if (view.Recovery is not { Conflict: false } preview)
        {
            return;
        }
        var root = RequireProject();
        var editor = FindEditor(preview.Path);
        if (view.MergeEditor is { } draft)
        {
            // 合并先进入可撤销的编辑稿，保留用户保存时的磁盘并发检查。
            var disk = await services.Files.ReadAsync(root, preview.Path, token);
            if (editor != draft || FindEditor(preview.Path) != draft || !ReferenceEquals(view.MergeVersion, draft.Buffer.Version) ||
                disk.Text != preview.Current || disk.IsReadOnly || draft.Source.IsReadOnly || view.Recovery != preview)

            {
                throw StaleReview();
            }
            if (draft.Buffer.Text != preview.Proposed)
            {
                draft.Buffer.Replace(0, draft.Buffer.TextLength, preview.Proposed);
            }
            draft.Source = disk;
            draft.DiskConflict = null;
            UpdateEditorHeaders();
            ActivateEditor(draft);
            QueueEditorCheckpoint();
            view.ResetPreview();
            Status.Text = "已合并到编辑器，核对后保存。Ctrl+Z 可撤销。";
            return;
        }
        bool HasUnsavedChanges() => editor?.IsDirty == true && !(editor.Source.IsMissing && editor.Buffer.Text == editor.Source.Text);
        if (HasUnsavedChanges())

        {
            throw new StudioXException("GRAPHICAL_DIRTY", "此文件存在未保存的修改，请先核对或合并草稿。");
        }
        var scope = preview.Region is null ? "整个文件" : $"用户区「{preview.Region}」";
        var branchWarning = view.GitNotice.Text;
        if (branchWarning.Length > 0)
        {
            branchWarning += "\n";
        }
        if (!preview.CanRestore || MessageBox.Show(this, branchWarning + $"将按预览写入 {preview.Path} 的{scope}。确认恢复？",
            "恢复文件", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
        {
            return;
        }
        if (view.Recovery != preview || view != GitSnapshotsHost.Content || FindEditor(preview.Path) != editor ||
            HasUnsavedChanges())
        {
            throw StaleReview();
        }
        using (services.Builds.AcquireMaintenance(token))

        {
            await services.GraphicalProjects.Snapshots.RestoreAsync(root, preview, token);
        }
        await ResynchronizeProjectFilesAsync(token);
        await RefreshGitSnapshotsAsync(view, token);
        view.Message.Text = Status.Text = $"已恢复 {preview.Path} 的{scope}，请重新编译。";
    }
}
