namespace StudioX.Desktop;

using System.Windows;
using StudioX.Application.CodeIntelligence;
using StudioX.Foundation;

public partial class MainWindow
{
    private const string VerilogSynthesisOrigin = "Verilog 综合";
    private string? hdlWorkflowProject;

    private async void VerilogSynthesis_Click(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        EnsureNoActiveDebug();
        var root = RequireProject();
        if (currentProjectManifest?.Logic is null)

        {
            throw new StudioXException("AG32_LOGIC_REQUIRED", "请先打开启用 Verilog 特殊模式的 AG32 工程。");
        }

        // 仅保存 HDL 编辑内容。此操作不应用引脚和互联草稿，也不保存 MCU 文件。
        foreach (var session in editorDocuments.Where(s => VerilogAssistanceService.Supports(s.Source.RelativePath)).ToArray())

        {
            await SaveEditorAsync(root, session, token);
        }
        // 检查时只读取当前设计草稿，避免提交未完成的时序约束或撤销联合构建凭据。
        var draft = hdlWorkflowProject == root && HdlWorkflow.BuildDirty ? HdlWorkflow.ReadBuild() : null;

        var revision = ++diagnosticRevision;
        foreach (var path in buildDiagnostics.Keys.Where(path =>
            VerilogAssistanceService.Supports(path) || buildDiagnostics[path].Origin == VerilogSynthesisOrigin).ToArray())

        {
            buildDiagnostics.Remove(path);
        }
        RefreshDiagnosticMarkers();
        HideSymbolHover();

        var report = await RunBuildOutputOperationAsync(VerilogSynthesisOrigin,
            (progress, output) => services.HdlWorkflow.CheckVerilogAsync(root, token, progress, output, draft),
            result => result.Success,
            result => result.Success ? "Verilog 综合检查通过，未生成位流。" : "Verilog 综合检查失败，请查看输出。",
            token, compiling: true, state: "综合中");
        if (report.LogPath is { } pathToLog)
        {
            Log("综合日志：" + pathToLog);
        }
        await PublishBuildDiagnosticsAsync(root, report.Log, revision, token, origin: VerilogSynthesisOrigin);
        if (!report.Success && problemRows.Any(row => row.Origin == VerilogSynthesisOrigin && !row.Diagnostic.IsWarning))

        {
            Status.Text = "Verilog 综合检查失败，可在“问题”中双击错误定位源码。";
        }
    });

    private void InitializeHdlWorkflow()
    {
        HdlWorkflow.WaveformRequested += (_, _) => ShowDocument(HdlWaveformTab);
        HdlWaveformPage.SimulationEndAction.Click += async (_, _) =>
        {
            if (HdlWorkflow.Result is not { } result)
            {
                return;
            }
            if (result.ReachedTimeLimit)
            {
                ShowDocument(HdlWorkflowTab);
                HdlWorkflow.FocusTimeField(HdlWorkflow.Duration);
            }
            else if (result.StopLocation is { } stop)

            {
                await RunAsync(token => NavigateHdlSourceAsync($"{stop.File}:{stop.Line}.1", token));
            }
            else

            {
                await RunAsync(token => OpenSourceAsync(result.Settings.TestbenchFile, token));
            }
        };
        HdlWorkflow.ResultMarkedStale += (_, _) => HdlWaveformPage.MarkStale();
        HdlWorkflow.SaveBuildRequested += async (_, _) => await RunAsync(SaveHdlBuildSettingsAsync);
        HdlWorkflow.SelectSignalsRequested += async (_, _) => await RunAsync(SelectHdlSignalsAsync);
        HdlWorkflow.RunRequested += async (_, _) => await RunAsync(async token =>
        {
            var root = RequireProject();
            if (HdlWorkflow.ReadSimulation() is not { } settings)
            {
                return;
            }
            await SaveAllSourcesAsync(root, token);
            await services.HdlWorkflow.SaveSimulationAsync(root, settings, token);
            ClearHdlResult("正在运行 RTL testbench，可使用顶部停止按钮取消…");
            try
            {
                var result = await RunBuildOutputOperationAsync("RTL 仿真",
                    (progress, output) => services.HdlWorkflow.SimulateAsync(root, settings, token, progress, output),
                    _ => true, HdlWorkflowView.EndSummary, token);
                if (projectDirectory == root)
                {
                    HdlWorkflow.ShowResult(result);
                    HdlWaveformPage.SetWaveform(result.Waveform);
                    HdlWaveformPage.SimulationEndText.Text = HdlWorkflowView.EndSummary(result);
                    HdlWaveformPage.SimulationEndAction.Content = result.ReachedTimeLimit ? "调整仿真时长"
                        : result.StopLocation is null ? "编辑 testbench" : "定位结束语句";
                    HdlWaveformPage.SimulationEndPanel.Visibility = Visibility.Visible;
                    ShowDocument(HdlWaveformTab);
                }
                Log("RTL 仿真日志：" + result.LogPath);
                Status.Text = HdlWorkflowView.EndSummary(result);
            }
            catch (StudioXException error) when (error.Code is "HDL_SIM_TIMEOUT" or "HDL_SIM_CAPTURE_START")
            {
                if (projectDirectory == root)
                {
                    ClearHdlResult("");
                    var timeout = error.Code == "HDL_SIM_TIMEOUT";
                    HdlWorkflow.ShowTimeIssue(error.Message.Split('\n')[0], timeout ? HdlWorkflow.Timeout : HdlWorkflow.CaptureStart);
                    Status.Text = timeout ? "仿真器运行超时。" : "未到达波形记录起点。";
                }
                Log(error.Message);
            }
            catch (StudioXException error) when (error.Code is "HDL_SIM_SIGNAL" or "HDL_SIM_WAVE_LIMIT")
            {
                if (projectDirectory == root)
                {
                    ClearHdlResult("");
                    HdlWorkflow.ShowSignalIssue(error.Message);
                    Status.Text = "请调整记录信号后重试。";
                }
                Log(error.Message);
            }
            catch (Exception error)
            {
                if (projectDirectory == root)
                {
                    ClearHdlResult("仿真失败或取消，未显示旧结果。" + error.Message);
                }
                throw;
            }
        });
        HdlWorkflow.EditBenchRequested += async (_, _) => await RunAsync(token => OpenSourceAsync(HdlWorkflow.TestbenchFile.Text.Trim(), token));
        HdlWorkflow.CreateBenchRequested += async (_, _) => await RunAsync(async token =>
        {
            var root = RequireProject();
            var path = PathBoundary.Resolve(root, HdlWorkflow.TestbenchFile.Text.Trim());
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (FindEditor(relative)?.IsDirty == true)

            {
                throw new StudioXException("HDL_SIM_BENCH_DIRTY", "testbench 有未保存的修改，请先保存或选择其他文件。");
            }
            await services.HdlWorkflow.CreateTestbenchAsync(root, relative, HdlWorkflow.TestbenchTop.Text.Trim(), token);
            if (FindEditor(relative) is { IsDirty: false } editor)

            {
                EditorSynchronizer.Apply(editor, await services.Files.ReadAsync(root, relative, token));
            }
            await RefreshProjectTreeAsync(relative, token: token);
            await OpenSourceAsync(relative, token);
        });
        HdlWorkflow.LogRequested += async (_, _) => await RunAsync(async token =>
        {
            if (HdlWorkflow.Result is { } result)
            {
                await OpenSourceAsync(Path.GetRelativePath(RequireProject(), result.LogPath).Replace('\\', '/'), token);
            }
        });
        HdlWorkflow.TimingReportRequested += async (_, _) => await RunAsync(async token =>
        {
            if (HdlWorkflow.TimingReport.SelectedItem is System.Windows.Controls.ComboBoxItem item)
            {
                await OpenSourceAsync(await services.HdlWorkflow.ReportPathAsync(RequireProject(), (string)item.Content, token), token);
            }
        });
        Activated += async (_, _) => await CheckHdlWorkflowFreshnessAsync();
        WorkspaceTabs.SelectionChanged += async (_, e) =>
        {
            if (e.OriginalSource == WorkspaceTabs && (HdlWorkflowTab.IsSelected || HdlWaveformTab.IsSelected))
            {
                await CheckHdlWorkflowFreshnessAsync();
            }
        };
    }

    private async Task SelectHdlSignalsAsync(CancellationToken token)
    {
        var root = RequireProject();
        if (HdlWorkflow.ReadSimulation() is not { } settings)
        {
            return;
        }
        var drafts = editorDocuments.Where(document => document.IsDirty && !Path.IsPathRooted(document.Source.RelativePath))
            .ToDictionary(document => document.Source.RelativePath.Replace('\\', '/'), document => document.Buffer.Text, StringComparer.OrdinalIgnoreCase);
        Status.Text = "正在读取当前 testbench 的信号…";
        var signals = await services.HdlWorkflow.ListWaveformSignalsAsync(root, settings, drafts, token);
        if (projectDirectory != root)

        {
            return;
        }
        if (signals.Length == 0)
        {
            const string message = "当前 testbench 中没有可选择的数字信号。请检查顶层名称和信号声明。";
            HdlWorkflow.ShowSignalIssue(message);
            Status.Text = message;
            return;
        }
        var dialog = new HdlSignalPickerWindow(signals, settings.WaveformSignals ?? []) { Owner = this };
        if (dialog.ShowDialog() == true)

        {
            HdlWorkflow.SetWaveformSignals(dialog.SelectedSignals);
        }
        Status.Text = "";
    }

    private void ClearHdlResult(string message)
    {
        HdlWorkflow.ClearResult(message);
        HdlWaveformPage.SimulationEndPanel.Visibility = Visibility.Collapsed;
        HdlWaveformTab.Visibility = Visibility.Collapsed;
        HdlWaveformPage.SetWaveform(null);
    }

    private async Task CheckHdlWorkflowFreshnessAsync()
    {
        if (HdlWorkflow.Result is not { } result || projectActionsBusy || closing)
        {
            return;
        }
        try
        {
            var dirty = editorDocuments.Any(document => document.IsDirty && result.Inputs.ContainsKey(document.Source.RelativePath));
            if ((dirty || !await services.HdlWorkflow.IsCurrentAsync(result)) && ReferenceEquals(result, HdlWorkflow.Result))
            {
                HdlWorkflow.MarkStale();
            }
        }
        catch (Exception error)
        {
            Log("仿真快照检查失败：" + error);
            if (ReferenceEquals(result, HdlWorkflow.Result))
            {
                HdlWorkflow.MarkStale();
            }
        }
    }

    private async Task SaveHdlBuildSettingsAsync(CancellationToken token)
    {
        if (hdlWorkflowProject != projectDirectory || !HdlWorkflow.BuildDirty)
        {
            return;
        }
        await services.HdlWorkflow.SaveBuildAsync(RequireProject(), HdlWorkflow.ReadBuild(), token);
        HdlWorkflow.MarkBuildSaved();
        Status.Text = "逻辑构建配置已保存，下次编译生效。";
    }

    private async void OpenHdlWorkflow_Click(object? sender, EventArgs e) => await RunAsync(OpenHdlWorkflowAsync);
    public Task ShowHdlWorkflowPageAsync() => RunAsync(OpenHdlWorkflowAsync);
    private async Task OpenHdlWorkflowAsync(CancellationToken token)
    {
        var root = RequireProject();
        if (hdlWorkflowProject != root)
        {
            HdlWorkflow.Load(await services.HdlWorkflow.ReadBuildAsync(root, token), await services.HdlWorkflow.ReadSimulationAsync(root, token));
            ClearHdlResult("尚未运行 RTL 仿真，请提供 testbench。");
            hdlWorkflowProject = root;
        }
        HdlWorkflowTab.Visibility = Visibility.Visible;
        ShowDocument(HdlWorkflowTab);
    }
}
