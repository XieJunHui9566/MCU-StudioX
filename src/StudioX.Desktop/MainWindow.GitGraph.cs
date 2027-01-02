namespace StudioX.Desktop;

using System.IO;
using System.Windows;
using StudioX.Engine;

public partial class MainWindow
{
    private async void GitGraph_Click(object sender, RoutedEventArgs e)
    {
        var fromSnapshots = GitSnapshotsHost.Visibility == Visibility.Visible;
        CloseGitSnapshots();
        ShowDocument(GitGraphTab);
        if (fromSnapshots)
        {
            await GitGraph.RefreshAsync();
        }
        else
        {
            await GitGraph.EnsureLoadedAsync();
        }
    }

    private void ShowAutoGit(bool enabled)
    {
        AutoGitMenu.IsChecked = enabled;
        // 工作台的菜单模板自绘，不显示系统的勾选标记。
        AutoGitMenu.InputGestureText = enabled ? "已开启" : "已关闭";
    }

    private async Task LoadAutoGitAsync(CancellationToken token)
    {
        try
        {
            ShowAutoGit(await services.ProjectGit.IsEnabledAsync(token));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ShowAutoGit(false);
            Log("读取自动初始化 Git 设置失败，未开启自动建仓。" + error);
        }
    }

    private async void AutoGit_Click(object sender, RoutedEventArgs e)
    {
        var enabled = AutoGitMenu.IsChecked;
        AutoGitMenu.IsEnabled = false;
        try
        {
            await services.ProjectGit.SetEnabledAsync(enabled);
            ShowAutoGit(enabled);
            Status.Text = enabled ? "下次打开或新建独立工程时自动初始化 Git。" : "已关闭自动初始化 Git，已有仓库保持不变。";
        }
        catch (Exception error)
        {
            ShowAutoGit(!enabled);
            Log(error.ToString());
            Status.Text = "无法保存自动初始化 Git 设置。" + error.Message;
        }
        finally
        {
            AutoGitMenu.IsEnabled = true;
        }
    }

    private async Task InitializeProjectGitAsync(string directory, CancellationToken token)
    {
        try
        {
            if (!await services.ProjectGit.EnsureInitializedAsync(directory, token))
            {
                return;
            }
            Log("已在工程目录初始化本地 Git 仓库。可以在「工具 → Git 与协作」关闭自动初始化。");
            if (GitGraphTab.IsSelected && GitGraph.RepositoryDirectory == directory)

            {
                await GitGraph.RefreshAsync();
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Log("自动初始化本地 Git 仓库失败，工程仍可使用。" + error);
        }
    }

    private async Task<bool> PrepareGitStageAsync(CancellationToken token)
    {
        if (GitGraph.RepositoryDirectory is not { } directory)
        {
            return false;
        }
        if (!GitGraphAffectsOpenProject(directory))
        {
            return true;
        }
        if (!editorDocuments.Any(session => session.IsDirty))
        {
            return true;
        }
        var choice = MessageBox.Show(this,
            "有尚未保存的代码文件。暂存前是否保存全部文件？",
            "暂存文件", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (choice != MessageBoxResult.Yes)
        {
            return false;
        }
        await SaveAllSourcesAsync(projectDirectory!, token);
        return true;
    }

    private async Task<bool> PrepareGitWorkingTreeChangeAsync(CancellationToken token)
    {
        var directory = GitGraph.RepositoryDirectory;
        if (directory is null)
        {
            return false;
        }
        if (!GitGraphAffectsOpenProject(directory))
        {
            return true;
        }
        if (services.Debugger.IsActive)
        {
            MessageBox.Show(this, "请先结束调试，再切换分支、合并或拉取。", "Git 工作区操作", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        if (InterconnectDocument is { Busy: true } or { HasDraft: true })
        {
            ShowDocument(Ag32InterconnectTab);
            Status.Text = "请先完成片内互联操作或处理草稿，再更新 Git 工作区。";
            return false;
        }
        if (!editorDocuments.Any(session => session.IsDirty))
        {
            return true;
        }
        var choice = MessageBox.Show(this,
            "有尚未保存的代码文件。切换分支、合并或拉取前，是否保存全部文件？",
            "保存代码文件", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (choice != MessageBoxResult.Yes)
        {
            return false;
        }
        await SaveAllSourcesAsync(projectDirectory!, token);
        return true;
    }

    private async Task ApplyGitWorkingTreeChangeAsync(CancellationToken token)
    {
        if (projectDirectory is not { } directory)
        {
            return;
        }
        if (GitGraph.RepositoryDirectory is not { } repository || !GitGraphAffectsOpenProject(repository))
        {
            return;
        }
        bool IsCurrentProject() => !token.IsCancellationRequested &&
            string.Equals(projectDirectory, directory, StringComparison.OrdinalIgnoreCase);
        // Git 可能改写代码与工程清单；丢弃已保存标签的旧快照，防止旧文本覆盖新分支。
        CancelBuildMemoryRefresh();
        ClearAg32Documents();
        ClearEditorDocuments();
        BuildMemory.SetMessage("Git 更新了工作区；重新编译后显示当前分支的占用。");
        var manifestReady = true;
        try
        {
            var project = await ProjectService.ReadAsync(directory, token);
            if (!IsCurrentProject())
            {
                return;
            }
            SetProjectDetailsMode(project);
            UpdateProjectLabels(project);
            await PopulateProjectTreeAsync(project.Name, token: token);
            await services.Debugger.OpenProjectAsync(directory, token);
            if (!IsCurrentProject())
            {
                return;
            }
            var downloadConfiguration = await services.Downloads.ConfigurationAsync(directory, token);
            if (!IsCurrentProject())
            {
                return;
            }
            ApplyDownloadConfiguration(downloadConfiguration);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (!IsCurrentProject())
            {
                return;
            }
            manifestReady = false;
            await PopulateProjectTreeAsync(WindowProjectTitle.Text, token: token);
            Log("Git 更新后工程清单读取失败：" + ex);
        }
        try
        {
            if (!IsCurrentProject())
            {
                return;
            }
            await services.Intelligence.StopAsync();
            if (!IsCurrentProject())
            {
                return;
            }
            if (currentProjectManifest?.Kind != ProjectKind.Zephyr)
            {
                await services.Intelligence.StartAsync(directory, token);
                QueueLiveDiagnostics();
            }
            if (!IsCurrentProject())
            {
                return;
            }
            QueueOutlineRefresh(clear: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log("Git 工作区更新后代码索引刷新失败：" + ex);
        }
        if (!IsCurrentProject())
        {
            return;
        }
        Status.Text = manifestReady
            ? "Git 工作区已更新；代码标签已关闭，请按需重新打开。"
            : "Git 工作区已更新，但当前分支的工程清单无法读取；请查看构建日志并切回可用分支。";
    }

    private bool GitGraphAffectsOpenProject(string repository)
    {
        if (projectDirectory is null)
        {
            return false;
        }
        var relative = Path.GetRelativePath(repository, projectDirectory);
        return relative == "." || relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative);
    }
}
