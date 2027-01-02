namespace StudioX.Desktop;

using System.Windows;
using StudioX.Application;
using StudioX.Application.Editing;
using StudioX.Engine;

public partial class MainWindow
{
    private void UpdateProjectLabels(ProjectManifest project)
    {
        WindowProjectTitle.Text = project.Name;
        Title = project.Name + " — MCU StudioX";
        BuildConfiguration.Text = project.Kind switch
        {
            ProjectKind.Zephyr => "Zephyr",
            ProjectKind.MicroPython => "MicroPython",
            ProjectKind.Arduino => "Arduino",
            ProjectKind.Pic => "PIC / XC8 C99",
            _ => project.Vendor?.TargetName ?? project.CubeMx?.ConfigurePreset ?? project.CubeMx?.BuildType ?? "Debug"
        };
        DeviceLabel.Text = project.Kind switch
        {
            ProjectKind.Arduino => "开发板 / " + StudioX.Engine.Arduino.ArduinoBoard.Require(project.Arduino!.BoardId).DisplayName,
            ProjectKind.Zephyr when project.Zephyr?.FormatVersion != 2 => "板级目标 / " + project.Zephyr!.BoardTarget,
            _ => "器件 / " + project.DeviceId
        };
        ToolsetLabel.Text = project.Kind switch
        {
            ProjectKind.Zephyr => "Zephyr " + project.Zephyr!.ZephyrVersion + " · " + project.DeviceId,
            ProjectKind.MicroPython => "MicroPython " + project.MicroPython!.Version + " · " + project.MicroPython.Board,
            ProjectKind.Arduino => project.Arduino!.Platform.DisplayName + " / CLI " + StudioX.Engine.Arduino.ArduinoPlatform.CliVersion,
            _ => $"开发环境组件 / {project.ToolsetId} {project.ToolsetVersion}"
        };
    }

    private async Task OpenProjectAsync(string directory, CancellationToken token, Func<SourceDocument, MessageBoxResult>? decide = null,
        ProjectManifest? inspected = null, EditorWorkspaceSnapshot? recovery = null)
    {
        directory = Path.GetFullPath(directory);
        if (string.Equals(projectDirectory, directory, StringComparison.OrdinalIgnoreCase))
        {
            if (activeEditor is not null)
            {
                ShowDocument(activeEditor.Tab);
            }
            if (inspected is not null)
            {
                Status.Text = "已打开 " + inspected.Name;
            }
            return;
        }
        // 先确认目标仍是工程，再关闭当前文档和调试会话。
        var project = inspected ?? await Task.Run(() => ProjectService.ReadAsync(directory, token), token);
        if (!await ConfirmDocumentsAsync(decide))
        {
            Status.Text = "已取消切换工程。";
            return;
        }
        // 关闭确认已经完成。旧工程尚未卸下时，两组文档都不能再产生未经确认的修改。
        var wasEnabled = editorGroups!.IsEnabled;
        Task<PreparedEditors> editors;
        Task<DownloadConfiguration?> configuration;
        try
        {
            if (projectDirectory is not null)
            {
                editorGroups.IsEnabled = false;
            }
            await Task.Run(() => services.McuCodeGeneration.RecoverAsync(directory, token), token);
            // 厂商生成事务恢复后再取保存基线。磁盘读取、正文分行与下载配置互不依赖。
            var owner = Dispatcher.Thread;
            editors = Task.Run(() => PrepareEditorsAsync(directory, project, recovery, owner, token), token);
            configuration = Task.Run(() => services.Downloads.ConfigurationAsync(directory, token), token);
            await Task.WhenAll(editors, configuration);
            token.ThrowIfCancellationRequested();
            // 新入口损坏、下载配置解析失败或读取时取消，不能让仍显示的旧工程丢掉监听和代码提示。
            await projectTransitions.StopCurrentAsync(token);
            CancelBuildMemoryRefresh();
            CancelProjectTreeLoading();
            loadingProjectDirectories.Clear();
            loadedProjectDirectories.Clear();
            ProjectTree.Items.Clear();
            ClearAg32Documents();
            ClearEditorDocuments();
        }
        finally
        {
            editorGroups.IsEnabled = wasEnabled;
        }
        var prepared = await editors;
        projectDirectory = directory;
        ResetBuildHistory();
        ResetFirstProjectEvidence();
        lastFailure = "";
        healthDirectory = directory;
        projectHealthView?.Invalidate();
        ClearHdlSchematic();
        ResetAiForProjectChange();
        RefreshSkillsForProjectChange();
        GitGraph.SetProject(directory);
        GitHubWorkspace.SetProject(directory);
        BuildMemory.SetMessage("正在读取上次构建的占用…");
        SetProjectDetailsMode(project);
        // 新目录生效时同步切换下载配置，不能在后续等待被取消时留下旧工程的探针信息。
        ApplyDownloadConfiguration(await configuration);
        ProjectLabel.Text = directory;
        UpdateProjectLabels(project);
        StartProjectSynchronization(directory);
        string? cubeWarning = null;
        if (recovery is not null)
        {
            // 在下一次可取消的等待前交接全部草稿。工程树、插件、CMake 和索引无需阻塞首屏。
            await RestoreEditorTabsAsync(recovery, prepared.Restored);
            cubeWarning = await ProtectCubeMxSourceAsync(directory, null, "CubeMX 恢复工程", token);
        }
        await ProjectTerminal.SetProjectAsync(directory);
        await Task.Run(() => services.Debugger.OpenProjectAsync(directory, token), token);
        // 新建入口负责关闭确认；器件与模板入口仅展示当前工程配置。
        PackagesTab.Visibility = Visibility.Collapsed;
        if (prepared.Entry is { } entry)
        {
            // 配置已在后台预读，绑定工具栏后主动让出一帧，避免与首次编辑器布局占用同一轮输入调度。
            await Dispatcher.InvokeAsync(static () =>
            {
            }, System.Windows.Threading.DispatcherPriority.Background, token);
            ShowPreparedSource(new EditorDocumentSession(entry));
            cubeWarning = await ProtectCubeMxSourceAsync(directory, entry.Source, "CubeMX 打开工程", token);
        }
        else if (recovery is null)
        {
            ShowDocument(WelcomeTab);
        }
        // 首次挂入编辑器会触发布局与语法渲染，先处理输入和这一帧，再展开工程树，避免累计成一次长停顿。
        await Dispatcher.InvokeAsync(() =>
        {
        }, System.Windows.Threading.DispatcherPriority.Background);
        await PopulateProjectTreeAsync(project.Name, token: token);
        await InitializeProjectGitAsync(directory, token);
        if (project.Kind == ProjectKind.MicroPython)
        {
            BuildMemory.SetMessage("脚本在板上解释器中运行；请使用 MicroPython 页面。");
            MicroPythonPanel.SetProject(directory, project.MicroPython);
            await services.RecentProjects.RememberAsync(project.Name, directory, token);
            await RefreshRecentAsync(token);
            Status.Text = "已打开 " + project.Name + " · MicroPython 编辑已就绪；点击顶部下载按钮选择串口并下载脚本。";
            return;
        }
        MicroPythonPanel.SetProject(null, null);
        if (project.Kind == ProjectKind.Arduino)
        {
            BuildMemory.SetMessage("Arduino 构建输出包含 Flash / RAM 占用；尚未进行实板验证。");
        }
        if (project.Kind == ProjectKind.Pic)
        {
            BuildMemory.SetMessage(project.Pic!.CapacityDescription + "；占用见 XC8 输出。当前支持 HEX 导出，尚未接入烧录与调试。");
        }
        if (project.Kind is not (ProjectKind.Zephyr or ProjectKind.Arduino or ProjectKind.Pic))
        {
            QueueBuildMemoryRefresh(directory);
        }
        await services.RecentProjects.RememberAsync(project.Name, directory, token);
        await RefreshRecentAsync(token);
        await ReloadPluginWorkspaceAsync(token);
        if (project.Kind == ProjectKind.Zephyr)
        {
            BuildMemory.SetMessage(IsLegacyZephyrProject ? "历史实验工程仅支持打开和编辑。" : "Zephyr 存储区占用见构建输出的 Memory region 表。");
            var boardDts = await services.ZephyrProjects.FindBoardDevicetreeAsync(directory, project, token);
            ZephyrDeviceTreeButton.IsEnabled = boardDts is not null;
            if (boardDts is not null && recovery is null)
            {
                await ShowZephyrBoardDevicetreeAsync(boardDts, token);
            }
            else if (boardDts is null)
            {
                Status.Text = "已打开 " + project.Name + " · Zephyr；此工程没有板级 DTS 源文件。";
            }
            QueueOutlineRefresh(clear: true);
            if (IsLegacyZephyrProject || !File.Exists(Path.Combine(directory, ".build/compile_commands.json")))
            {
                return;
            }
        }
        Status.Text = "正在准备代码提示…";
        try
        {
            if (project.Kind is ProjectKind.CubeMx or ProjectKind.Vendor && !await ConfigureImportedAsync(directory, token))
            {
                Status.Text = "工程已打开；CMake 配置失败，请查看构建日志并修正工程配置。";
                return;
            }
            Status.Text = "正在准备代码索引与提示…";
            await services.Intelligence.StartAsync(directory, token);
            QueueLiveDiagnostics();
            Status.Text = IsStcSdccProject ? "已打开 " + project.Name + " · 通用 C 代码提示已就绪；8051 扩展语义以 SDCC 编译为准"
                : cubeWarning ?? "已打开 " + project.Name + " · " + services.Intelligence.StatusDescription;
            QueueOutlineRefresh(clear: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await RecordAnalysisFailureAsync("打开工程的代码索引", ex);
            Status.Text = "工程已打开；代码提示不可用：" + ex.Message;
        }
    }

    private async void CloseProject_Click(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (await CloseProjectAsync(token))
        {
            ShowDocument(WelcomeTab);
        }
    });

    private async Task<bool> CloseProjectAsync(CancellationToken token, Func<SourceDocument, MessageBoxResult>? decide = null)
    {
        CancelFreeRtosRead();
        if (projectDirectory is null)
        {
            return true;
        }
        token.ThrowIfCancellationRequested();
        if (!await ConfirmDocumentsAsync(decide))
        {
            Status.Text = "已取消关闭工程。";
            return false;
        }
        token.ThrowIfCancellationRequested();
        var wasEnabled = WorkspaceTabs.IsEnabled;
        WorkspaceTabs.IsEnabled = false;
        try
        {
            await projectTransitions.StopCurrentAsync(token);
            CancelProjectTreeLoading();
            // 清空控件不会释放目录集合中引用的整棵子树，大工程关闭后应立即解除这些引用。
            loadingProjectDirectories.Clear();
            loadedProjectDirectories.Clear();
            CancelBuildMemoryRefresh();
            ClearAg32Documents();
            ClearEditorDocuments();
            projectDirectory = null;
            ResetBuildHistory();
            ResetFirstProjectEvidence();
            ClearHdlSchematic();
            ResetAiForProjectChange();
            RefreshSkillsForProjectChange();
            GitGraph.SetProject(null);
            GitHubWorkspace.SetProject(null);
            BuildMemory.SetMessage("打开工程并编译后显示占用。");
            SetProjectDetailsMode(null);
            PackagesTab.Visibility = Visibility.Collapsed;
            await ProjectTerminal.SetProjectAsync(null);
            ApplyDownloadConfiguration(null);
            explorerMenuEntry = null;
            explorerMouseContext = false;
            contextOffset = null;
            contextFromMouse = false;
            ProjectTree.Items.Clear();
            ProjectTree.Visibility = Visibility.Collapsed;
            EmptyProject.Visibility = Visibility.Visible;
            ProjectLabel.Text = "工作区";
            DeviceLabel.Text = "器件未选择";
            ToolsetLabel.Text = "";
            WindowProjectTitle.Text = "欢迎";
            Title = "MCU StudioX";
            BuildConfiguration.Text = "无构建目标";
            EditorBreadcrumb.Text = "";
            EditorBreadcrumb.ToolTip = null;
            EditorLanguage.Text = "";
            StatusLanguage.Text = "";
            StatusEncoding.Text = "";
            EditorPosition.Text = "";
            BuildLog.Clear();
            UpdateProjectActions(busy: false);
            Status.Text = "已关闭工程。";
            return true;
        }
        finally
        {
            WorkspaceTabs.IsEnabled = wasEnabled;
        }
    }

    private async Task BeginNewProjectAsync(CancellationToken token, Func<SourceDocument, MessageBoxResult>? decide = null)
    {
        if (!await CloseProjectAsync(token, decide))
        {
            return;
        }
        SetProjectDetailsMode(null);
        ShowDocument(PackagesTab);
        PackageStatus.Text = "正在读取器件目录…";
        ClearNewProjectAg32Configuration();
        await RefreshPacksAsync(token);
        SelectPack(null);
        DeviceSearch.Clear();
        ProjectName.Text = "my_firmware";
        Status.Text = "请选择器件厂商，创建新工程。";
        StartBundledPackCheck();
    }

    private void UpdateProjectActions(bool busy)
    {
        projectActionsBusy = busy;
        if (InterconnectDocument is { Busy: false } editor)
        {
            editor.Pages.IsEnabled = !busy;
        }
        if (Ag32ImportTab.Content is Ag32ConfigurationPreviewView preview)
        {
            preview.IsEnabled = !busy;
        }
        RefreshNewProjectAg32Configuration();
        var available = projectDirectory is not null && !busy;
        VerifyProjectComponentsButton.IsEnabled = available;
        BuildButton.IsEnabled = BuildMenu.IsEnabled = available && ProjectCapabilities.For(currentProjectManifest).Build;
        CloseProjectMenu.IsEnabled = CloseProjectButton.IsEnabled = available;
        MicroPythonRunButton.Visibility = IsMicroPythonProject ? Visibility.Visible : Visibility.Collapsed;
        MicroPythonRunButton.IsEnabled = available && IsMicroPythonProject && !MicroPythonPanel.IsBusy;
        MicroPythonRunLabel.Text = MicroPythonPanel.IsScriptRunning ? "运行中…" : "开始运行";
        DownloadProbePicker.IsEnabled = available && supportsDownload && !IsPicProject && !IsArduinoProject && !IsMx251Project && !IsStcSdccProject && !IsEspressifProject && !IsZephyrProject && !IsMicroPythonProject;
        DownloadSettingsButton.IsEnabled = DownloadSettingsMenu.IsEnabled = available && supportsDownload;
        CancelButton.IsEnabled = !GitGraph.IsMutating && (operationCancellation is not null || buildMemoryCancellation is not null ||
            IsMicroPythonProject && (MicroPythonPanel.IsBusy || services.MicroPython.IsConnected));
        UpdateStcIspControls();
        UpdateMx251IspControls();
        UpdateDebugControls();
        RefreshAg32LogicUi(currentProjectManifest, busy);
        RefreshPluginCommandState();
    }
}
