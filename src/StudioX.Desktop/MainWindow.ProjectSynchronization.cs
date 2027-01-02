namespace StudioX.Desktop;

using System.Windows.Controls;
using System.Windows.Input;
using StudioX.Application;
using StudioX.Application.Editing;
using StudioX.Engine;

public partial class MainWindow
{
    private ProjectChangeSession? projectChangeSession;
    private CancellationTokenSource? projectSyncCancellation;
    private Task projectSyncTask = Task.CompletedTask;
    private ProjectChangeBatch? queuedProjectChanges;
    private readonly SemaphoreSlim projectSyncGate = new(1, 1);
    private event Action<ProjectChangeBatch>? ProjectFilesSynchronized;

    private void StartProjectSynchronization(string directory)
    {
        ResetSourceRegistration();
        var cancellation = new CancellationTokenSource();
        try
        {
            var session = services.ProjectChanges.Watch(directory);
            projectChangeSession = session;
            projectSyncCancellation = cancellation;
            session.Changed += batch =>
            {
                if (!Dispatcher.HasShutdownStarted)
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!IsCurrentProjectSynchronization(session) || cancellation.IsCancellationRequested)
                        {
                            return;
                        }
                        ProjectFilesSynchronized?.Invoke(batch);
                        queuedProjectChanges = queuedProjectChanges?.Merge(batch) ?? batch;
                        if (projectSyncTask.IsCompleted)
                        {
                            projectSyncTask = ApplyObservedProjectChangesAsync(session, cancellation.Token);
                        }
                    });
                }
            };
        }
        catch (Exception error)
        {
            cancellation.Dispose();
            Log("工程自动同步无法启动；可按 F5 重新核对：" + error);
        }
    }

    private bool IsCurrentProjectSynchronization(ProjectChangeSession session) => !closing && !closed &&
        ReferenceEquals(projectChangeSession, session) && string.Equals(projectDirectory, session.Directory, StringComparison.OrdinalIgnoreCase);

    private async Task ApplyObservedProjectChangesAsync(ProjectChangeSession session, CancellationToken token)
    {
        // 只在调度线程取走已合并的批次。等待配置或上一轮重载时，不为每轮文件通知再排一次全量刷新。
        while (IsCurrentProjectSynchronization(session) && queuedProjectChanges is not null)
        {
            try
            {
                await pendingOperation.WaitAsync(token);
                if (!IsCurrentProjectSynchronization(session) || queuedProjectChanges is not { } batch)
                {
                    return;
                }
                queuedProjectChanges = null;
                await SynchronizeProjectFilesAsync(batch, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                Log("工程文件自动同步失败；F5 可重试：" + error);
                if (pendingOperation.IsFaulted || pendingOperation.IsCanceled)
                {
                    return;
                }
            }
        }
    }

    private async Task StopProjectSynchronizationAsync()
    {
        var cancellation = projectSyncCancellation;
        projectChangeSession?.Dispose();
        projectChangeSession = null;
        projectSyncCancellation = null;
        queuedProjectChanges = null;
        cancellation?.Cancel();
        await projectSyncTask;
        cancellation?.Dispose();
        projectSyncTask = Task.CompletedTask;
        ResetSourceRegistration();
    }

    private Task<bool> ResynchronizeProjectFilesAsync(CancellationToken token = default) => projectDirectory is { } project
        ? SynchronizeProjectFilesAsync(new(project, 0, [], RequiresRescan: true), token) : Task.FromResult(false);

    private async Task<bool> SynchronizeProjectFilesAsync(ProjectChangeBatch batch, CancellationToken token = default)
    {
        await projectSyncGate.WaitAsync(token);
        try
        {
            var session = projectChangeSession;
            bool Current() => !closing && !closed && projectDirectory == batch.Directory && ReferenceEquals(projectChangeSession, session);
            if (!Current())
            {
                return false;
            }
            ObserveSourceRegistrationChanges(batch);
            ObserveGraphicalChanges(batch);
            if (batch.Diagnostic is not null)
            {
                Log("工程通知不完整，正在重新核对：" + batch.Diagnostic);
            }
            if (batch.AnalysisChanged)
            {
                services.Intelligence.InvalidateDiagnostics();
                liveDiagnosticCancellation?.Cancel();
                CloseCodeAssistance();
                agentEditorSession?.InvalidateValidation();
            }
            foreach (var change in batch.Changes.Where(change => change.Kind == ProjectFileChangeKind.Renamed))
            {
                RemapProjectDocuments(change.PreviousPath!, change.Path);
            }
            var needsReview = false;
            string? generationNotice = null;
            bool IsConfiguration(string path) => !path.StartsWith(".build/", StringComparison.OrdinalIgnoreCase) &&
                (currentProjectManifest?.Kind == ProjectKind.Vendor ? ProjectChangePolicy.IsVendorConfiguration(path)
                    : path.EndsWith(".ioc", StringComparison.OrdinalIgnoreCase));
            var standalone = currentProjectManifest?.Vendor?.StandaloneCMake == true;
            if (!standalone && currentProjectManifest is { Kind: ProjectKind.CubeMx or ProjectKind.Vendor } imported && (batch.RequiresRescan ||
                batch.Changes.Any(change => IsConfiguration(change.Path) ||
                    change.PreviousPath is { } previous && IsConfiguration(previous))))
            {
                var configuration = await Task.Run(() => services.Downloads.ConfigurationAsync(batch.Directory, token), token);
                if (!Current())
                {
                    return false;
                }
                ApplyDownloadConfiguration(configuration);
                generationNotice = configuration is null ? OpenOcdService.UnavailableMessage(imported)
                    : $"{imported.Vendor?.Generator ?? "CubeMX"} 配置已变化。请等代码生成结束后重新编译。";
                Log(generationNotice);
            }
            bool BuildInput(string path) => !path.StartsWith(".build/", StringComparison.OrdinalIgnoreCase) &&
                !(standalone && StandaloneCMakeInputs.Excludes(path)) && ProjectChangePolicy.IsBuildInput(path);
            var affectedPaths = new AffectedProjectPaths(batch);
            var invalidateBuild = batch.RequiresRescan || batch.Changes.Any(change => BuildInput(change.Path) && FindEditor(change.Path) is null ||
                change.PreviousPath is { } previous && BuildInput(previous));
            foreach (var editor in editorDocuments.ToArray())
            {
                var baseline = editor.Source;
                var path = baseline.RelativePath;
                if (!affectedPaths.Includes(path))
                {
                    continue;
                }
                try
                {
                    // 路径校验、打开文件和缓存命中时的解码也放在后台。保存或关闭过的标签不能套用旧读数。
                    var disk = await Task.Run(() => services.Files.ReadAsync(batch.Directory, path, token), token);
                    if (!Current())
                    {
                        return needsReview;
                    }
                    if (!editorDocuments.Contains(editor) || !ReferenceEquals(editor.Source, baseline))
                    {
                        continue;
                    }
                    projectChangeSession?.TrackPath(path);
                    if (disk.DiskHash != baseline.DiskHash && BuildInput(path))
                    {
                        invalidateBuild = true;
                        if (ProjectConfigurationLauncher.IocFile(currentProjectManifest) is not null && CubeMxSourceProtection.IsGeneratedSource(editor.Source))
                        {
                            // 保存磁盘同步前的基线。脏缓冲区仍由 EditorSynchronizer 保留，绝不自动合并。
                            var previous = editor.Source;
                            await ProtectCubeMxSourceAsync(batch.Directory, previous, "CubeMX 外部更新前", token);
                            if (!Current() || !editorDocuments.Contains(editor) || editor.Source != previous)
                            {
                                continue;
                            }
                            if (CubeMxSourceProtection.Warning(previous) is not null && CubeMxSourceProtection.Warning(disk) is null)
                            {
                                generationNotice = "CubeMX 主循环的非保留区已变化，请核对 main.c。可通过「编辑 → 本地历史」查看更新前的代码。";
                                Log(generationNotice);
                            }
                        }
                    }
                    if (editorDocuments.Contains(editor) && editor.Source.RelativePath == path)
                    {
                        var result = EditorSynchronizer.Apply(editor, disk);
                        if (result == EditorDiskSyncResult.UnsavedChangesPreserved)
                        {
                            needsReview = true;
                            Log(path + "：" + editor.DiskConflict);
                        }
                        else if (result == EditorDiskSyncResult.Updated)
                        {
                            QueuePluginDocumentEvent("document.changed", editor);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error)
                {
                    if (!Current())
                    {
                        return needsReview;
                    }
                    if (!editorDocuments.Contains(editor) || !ReferenceEquals(editor.Source, baseline))
                    {
                        continue;
                    }
                    var missing = error is FileNotFoundException or DirectoryNotFoundException;
                    invalidateBuild |= BuildInput(path);
                    EditorSynchronizer.PreserveUnavailable(editor, missing,
                        missing ? "磁盘文件已删除，编辑内容保留；保存可重新创建，重现的文件不会被覆盖。" : "磁盘文件无法读取，编辑内容和保存基线已保留：" + error.Message);
                    Log(path + " 同步失败：" + error);
                    needsReview = true;
                }
            }
            if (!Current())
            {
                return needsReview;
            }
            if (invalidateBuild)
            {
                ClearBuildDiagnostics();
                CancelBuildMemoryRefresh();
                BuildMemory.SetMessage("工程输入已变化，重新编译后更新占用。");
                guideBuild = null;
                RefreshFirstProjectGuide();
            }
            if (batch.NamesChanged)
            {
                await SynchronizeProjectTreeAsync(batch, token, affectedPaths);
            }
            if (!Current())
            {
                return needsReview;
            }
            try
            {
                await services.Intelligence.RefreshFilesAsync(batch, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                await RecordAnalysisFailureAsync("工程文件已同步，语言服务需要重试", error);
            }
            if (Current())
            {
                RefreshActiveEditorMetadata();
                RefreshDiagnosticMarkers();
                QueueLiveDiagnostics();
                QueueOutlineRefresh(clear: true);
                QueueEditorCheckpoint();
                CommandManager.InvalidateRequerySuggested();
                if (batch.Revision == 0)
                {
                    ProjectFilesSynchronized?.Invoke(batch);
                }
                if (needsReview)
                {
                    Status.Text = "工程文件已变化；未保存、已删除或无法读取的文档内容已保留，请核对带标记的标签。";
                }
                else if (generationNotice is not null)
                {
                    Status.Text = generationNotice;
                }
                else if (batch.Changes.Any(change => Path.GetFileName(change.Path).Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetExtension(change.Path).Equals(".cmake", StringComparison.OrdinalIgnoreCase)))
                {
                    Status.Text = "构建文件已变化；请配置或编译工程，更新实际编译参数。";
                }
            }
            return needsReview;
        }
        finally
        {
            projectSyncGate.Release();
        }
    }

    private void RemapProjectDocuments(string previous, string next)
    {
        string Remap(string path) => ProjectFileService.ContainsPath(previous, path) ? next + path[previous.Length..] : path;
        var affected = editorDocuments.Where(editor => ProjectFileService.ContainsPath(previous, editor.Source.RelativePath)).ToArray();
        if (affected.Any(editor => editorDocuments.Any(other => !affected.Contains(other) &&
            other.Source.RelativePath.Equals(Remap(editor.Source.RelativePath), StringComparison.OrdinalIgnoreCase))))
        {
            Log("磁盘改名目标已有打开的标签，保留两份编辑内容并等待核对：" + previous + " → " + next);
            return;
        }
        if (affected.Length > 0)
        {
            CaptureEditorView();
        }
        foreach (var editor in affected)
        {
            editor.Source = editor.Source with
            {
                RelativePath = Remap(editor.Source.RelativePath)
            };
            if (editor.Tab.Header is StackPanel { Children.Count: > 0 } row && row.Children[0] is StackPanel { Children.Count: > 0 } label && label.Children[0] is FileIcon icon)
            {
                label.Children.RemoveAt(0);
                label.Children.Insert(0, new FileIcon
                {
                    FileName = editor.Source.RelativePath,
                    Width = icon.Width,
                    Height = icon.Height,
                    Margin = icon.Margin,
                    VerticalAlignment = icon.VerticalAlignment
                });
            }
        }
        for (var i = 0; i < navigationBack.Count; i++)
        {
            navigationBack[i] = navigationBack[i] with
            {
                Path = Remap(navigationBack[i].Path)
            };
        }
        for (var i = 0; i < navigationForward.Count; i++)
        {
            navigationForward[i] = navigationForward[i] with
            {
                Path = Remap(navigationForward[i].Path)
            };
        }
        if (affected.Length > 0)
        {
            UpdateEditorHeaders();
            RefreshActiveEditorMetadata();
        }
    }
}
