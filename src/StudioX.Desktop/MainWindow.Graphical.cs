namespace StudioX.Desktop;

using System.Windows;
using StudioX.Application;
using StudioX.Application.CodeIntelligence;
using StudioX.Application.Editing;
using StudioX.Engine;

public partial class MainWindow
{
    private CancellationTokenSource? graphicalRead;
    private GraphicalHardwareReport? graphicalHints;
    private string? graphicalRoot;
    private string? graphicalFile;
    private bool graphicalHasSnapshot;

    private void InitializeGraphicalCommands()
    {
        GitGraph.SnapshotsButton.Click += GitSnapshots_Click;
        workbenchCommands.Add(new("Git 快照与恢复", "", () => GitSnapshotsMenu.IsEnabled, ShowGitSnapshotsAsync));
    }

    private void UpdateGitSnapshotEntry()
    {
        // GitHub 可临时切换到其他仓库，恢复点始终属于当前打开的工程。
        GitGraph.SnapshotsButton.Visibility = graphicalRoot != null &&
            GitGraph.RepositoryDirectory is { } repository && GitGraphAffectsOpenProject(repository)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetGraphicalProject(ProjectManifest? project)
    {
        var file = GraphicalProjectAdapter.For(project) != null ? GraphicalProjectAdapter.ConfigurationFile(project) : null;
        var root = file == null ? null : projectDirectory;
        GitSnapshotsMenu.IsEnabled = root != null && !projectActionsBusy;
        var changed = graphicalRoot != root || graphicalFile != file;
        graphicalRoot = root;
        graphicalFile = file;
        UpdateGitSnapshotEntry();
        if (!changed)
        {
            return;
        }
        graphicalRead?.Cancel();
        graphicalHasSnapshot = false;
        graphicalHints = null;
        CloseGitSnapshots();
        IndicateGraphicalChanges(null);
        if (root != null)
        {
            QueueGraphicalRead(false);
        }
    }

    private void IndicateGraphicalChanges(GraphicalSnapshotReport? report)
    {
        graphicalHasSnapshot = report != null;
        var changes = report?.Changes.Count ?? 0;
        GitGraph.SnapshotsButton.Content = changes > 0 ? $"快照与恢复 ({changes})" : "快照与恢复";
        GitGraph.SnapshotsButton.ToolTip = changes > 0
            ? $"对比恢复点有 {changes} 个文件变化，{report!.AtRisk} 个用户区待核对。"
            : "检查再生成前的恢复点，预览并恢复用户代码。";
    }

    private void ObserveGraphicalChanges(ProjectChangeBatch batch)
    {
        if (graphicalRoot == null)
        {
            return;
        }
        bool Relevant(string path) => !path.StartsWith(".build/", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(path, graphicalFile, StringComparison.OrdinalIgnoreCase) ||
                graphicalHasSnapshot && ProjectChangePolicy.IsBuildInput(path));
        if (batch.RequiresRescan || batch.Changes.Any(c => Relevant(c.Path) || c.PreviousPath != null && Relevant(c.PreviousPath)))
        {
            if (GitSnapshotsHost.Content is GitSnapshotView view)
            {
                view.MarkStale();
            }
            QueueGraphicalRead(true);
        }
    }

    private void QueueGraphicalRead(bool delay)
    {
        if (graphicalRoot is not { } root || currentProjectManifest is not { } project)
        {
            return;
        }
        graphicalRead?.Cancel();
        var next = new CancellationTokenSource();
        graphicalRead = next;
        graphicalHints = null;
        _ = ReadAsync(next.Token);

        async Task ReadAsync(CancellationToken token)
        {
            try
            {
                if (delay)
                {
                    await Task.Delay(750, token);
                }
                try
                {
                    var hardware = await GraphicalHardwareService.ReadProjectAsync(root, project, false, token);
                    token.ThrowIfCancellationRequested();
                    graphicalHints = hardware;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // 厂商生成期间配置可能暂时缺失。仍需独立检查恢复点和用户文件。
                    if (!token.IsCancellationRequested && !closed && !closing)
                    {
                        Log("硬件配置暂不可用。" + error);
                    }
                }
                // 不在打开的关键路径上遍历源码。没有本地恢复点时仅检查索引是否存在。
                if (!delay)
                {
                    await Task.Delay(1200, token);
                }
                var snapshot = await services.GraphicalProjects.Snapshots.CompareAsync(root, token);
                token.ThrowIfCancellationRequested();
                if (!closing && !closed)
                {
                    IndicateGraphicalChanges(snapshot);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested && !closed && !closing)
                {
                    Log("图形工程后台核对失败，稍后可刷新。" + error);
                }
            }
            finally
            {
                if (ReferenceEquals(graphicalRead, next))
                {
                    graphicalRead = null;
                }
                next.Dispose();
            }
        }
    }

    private CodeSuggestion WithGraphicalHint(CodeSuggestion suggestion)
    {
        if (graphicalHints == null || IsCMakeDocument)
        {
            return suggestion;
        }
        var matches = graphicalHints.Find(suggestion.FilterText);
        return matches.Count == 0 ? suggestion : suggestion with
        {
            Documentation = "工程配置  ·  " + string.Join("  ·  ", matches.Take(4).Select(r => r.Name + " " + r.Value))
                + "\n" + suggestion.Documentation
        };
    }

    private async void GitSnapshots_Click(object sender, RoutedEventArgs e) => await ShowGitSnapshotsAsync();

    private void CloseGitSnapshots()
    {
        GitSnapshotsHost.Visibility = Visibility.Collapsed;
        GitSnapshotsHost.Content = null;
        GitGraph.Visibility = Visibility.Visible;
    }

    private Task ShowGitSnapshotsAsync() => RunAsync(async token =>
    {
        if (graphicalRoot == null || graphicalRoot != projectDirectory)
        {
            return;
        }
        if (GitSnapshotsHost.Content is not GitSnapshotView view)
        {
            view = new GitSnapshotView();
            view.Back.Click += GitGraph_Click;
            view.Refresh.Click += GitSnapshots_Click;
            view.Capture.Click += async (_, _) => await RunAsync(t => CaptureGraphicalAsync(view, t));
            view.Preview.Click += async (_, _) => await RunAsync(t => PreviewGraphicalAsync(view, false, t));
            view.Merge.Click += async (_, _) => await RunAsync(t => PreviewGraphicalAsync(view, true, t));
            view.Apply.Click += async (_, _) => await RunAsync(t => ApplyGraphicalAsync(view, t));
            GitSnapshotsHost.Content = view;
        }
        GitGraph.Visibility = Visibility.Collapsed;
        GitSnapshotsHost.Visibility = Visibility.Visible;
        ShowDocument(GitGraphTab);
        await RefreshGitSnapshotsAsync(view, token);
    });

    private async Task RefreshGitSnapshotsAsync(GitSnapshotView view, CancellationToken token)
    {
        var root = RequireProject();
        view.MarkStale();
        view.Message.Text = Status.Text = "正在核对恢复点与当前工程…";
        try
        {
            var report = await services.GraphicalProjects.Snapshots.ReviewAsync(root, token);
            if (GitSnapshotsHost.Content != view || projectDirectory != root)
            {
                return;
            }
            IndicateGraphicalChanges(report);
            view.Display(report);
            Status.Text = view.SnapshotStatus.Text;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (GitSnapshotsHost.Content != view || projectDirectory != root)
            {
                return;
            }
            view.MarkStale();
            view.Message.Text = Status.Text = "无法读取恢复点。" + error.Message;
            Log(error.ToString());
        }
    }
}
