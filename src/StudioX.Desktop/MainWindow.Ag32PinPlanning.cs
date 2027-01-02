namespace StudioX.Desktop;

using StudioX.Application;
using StudioX.Application.CodeIntelligence;
using StudioX.Engine;
using StudioX.Foundation;

public partial class MainWindow
{
    private string? ag32PinPlanProject;

    private void InitializeAg32PinPlanning()
    {
        Ag32PinMapping.PlannerCreated += InitializePlanner;
        Ag32PinMapping.Unloaded += (_, _) => ag32TabRefresh?.Cancel();
        Ag32PinMapping.InterconnectButton.Click += OpenAg32Interconnect_Click;
        Ag32PinMapping.ExportConfigurationRequested += ExportAg32Configuration_Click;
        Ag32PinMapping.ImportConfigurationFileRequested += ImportAg32ConfigurationFile_Click;
        Ag32PinMapping.ImportConfigurationProjectRequested += ImportAg32ConfigurationProject_Click;
    }

    private void InitializePlanner(Ag32PinPlanningView planner)
    {
        var bottomButton = planner.BottomPaneButton;
        planner.CallbackRequested += OpenAg32Callback_Click;
        bottomButton.Click += ToggleBottom_Click;
        void UpdateBottomButton() => bottomButton.Content = BottomPanel.Visibility == System.Windows.Visibility.Visible ? "收起底栏" : "展开底栏";
        BottomPanel.IsVisibleChanged += (_, _) => UpdateBottomButton();
        UpdateBottomButton();
        planner.ReloadRequested += ReloadAg32PinPlan_Click;
        planner.SaveRequested += SaveAg32PinPlan_Click;
        planner.OpenConstraintRequested += OpenAg32PinConstraint_Click;
        planner.OpenVerilogRequested += OpenAg32PlannerVerilog_Click;
        planner.RecommendedClockRequested += ApplyAg32RecommendedClock_Click;
    }

    private async void OpenAg32Interconnect_Click(object sender, System.Windows.RoutedEventArgs e) => await ShowAg32InterconnectAsync();

    internal Task ShowAg32InterconnectAsync() => RunAsync(async token =>
    {
        var root = RequireProject();
        if (currentProjectManifest is not { Logic: not null } project || projectDirectory != ag32PinPlanProject)
        {
            return;
        }
        if (InterconnectDocument != null)
        {
            ShowDocument(Ag32InterconnectTab);
            return;
        }
        var main = Ag32SystemSupport.FindMain(root, project);
        if (Ag32PinMapping.Planner.HasChanges || editorDocuments.Any(d => d.IsDirty &&
            (d.Source.RelativePath.Equals(main, StringComparison.OrdinalIgnoreCase) ||
             d.Source.RelativePath.Equals("logic/pins.ve", StringComparison.OrdinalIgnoreCase) ||
             VerilogAssistanceService.Supports(d.Source.RelativePath))))

        {
            throw new StudioXException("AG32_INTERCONNECT", "请先保存引脚分配、入口程序、VE 与 Verilog 草稿，再打开片内互联。");
        }
        await LoadInterconnectDocumentAsync(root, project, token);
    });

    private async Task LoadInterconnectDocumentAsync(string root, ProjectManifest project, CancellationToken token,
        Ag32InterconnectView? replacing = null)
    {
        var plan = services.Ag32PinPlanning.ReadAsync(root, token);
        var sources = Task.Run(() => Ag32InterconnectSources.ReadAsync(root, project, services.Files, token), token);
        await Task.WhenAll(plan, sources);
        var snapshot = await plan;
        var locations = await sources;
        token.ThrowIfCancellationRequested();
        if (projectDirectory != root || closing || InterconnectDocument != replacing)
        {
            return;
        }
        // 打开文档的操作到此结束。稍后的写入重新取得工程操作令牌，不能复用已经释放的令牌。
        Ag32InterconnectView? editor = null;
        editor = new Ag32InterconnectView(snapshot, ApplyAsync, locations)
        {
            IpLibrary = services.Ag32PinPlanning.IpLibrary,
            SelfTest = (ip, design) => services.Ag32PinPlanning.SelfTestAsync(root, ip, design, CancellationToken.None),
            CheckPackage = (package, design, progress, cancel) =>
                services.Ag32PinPlanning.CheckPackageAsync(root, package, progress, cancel, design)
        };
        editor.SourceRequested += async target => await RunAsync(ct => OpenInterconnectSourceAsync(root, target, ct));
        if (replacing?.IpTab.IsSelected == true && editor.IpTab.IsEnabled)
        {
            editor.IpTab.IsSelected = true;
        }
        ShowInterconnectDocument(editor, activate: replacing == null);

        Task ApplyAsync(Ag32InterconnectLink[] links, Ag32SoftIp[]? ips) => RunAsync(async ct =>
        {
            if (editor == null || projectDirectory != root || InterconnectDocument != editor)
            {
                return;
            }
            try
            {
                EnsureNoActiveDebug();
                await SaveAg32PinPlanAsync(root, ct, previewSnapshot: snapshot, links: links, ips: ips);
                await LoadInterconnectDocumentAsync(root, project, ct, editor);
            }
            catch (Exception error)
            {
                editor.ShowApplyError(error.Message);
                throw;
            }
        });
    }

    private async Task OpenInterconnectSourceAsync(string root, Ag32SignalLocation target, CancellationToken token)
    {
        if (projectDirectory != root)
        {
            return;
        }
        await OpenSourceAsync(target.Path, token);
        if (activeEditor?.Source.RelativePath != target.Path || target.Line > SourceEditor.Document.LineCount)
        {
            return;
        }
        var line = SourceEditor.Document.GetLineByNumber(target.Line);
        if (SourceEditor.Document.GetText(line) != target.Code)

        {
            throw new StudioXException("AG32_INTERCONNECT", "源码已变化，请重新读取信号路径。");
        }
        SourceEditor.CaretOffset = line.Offset;
        SourceEditor.ScrollToLine(target.Line);
        SourceEditor.Select(line.Offset, line.Length);
        SourceEditor.Focus();
    }

    private async void OpenAg32PlannerVerilog_Click(object? sender, EventArgs e) => await RunAsync(async token =>
    {
        if (projectDirectory == ag32PinPlanProject && currentProjectManifest?.Logic is { } logic)

        {
            await OpenSourceAsync(logic.VerilogFile, token);
        }
    });

    private async void OpenAg32Callback_Click(object? sender, string callback) => await RunAsync(async token =>
    {
        var root = RequireProject();
        if (root != ag32PinPlanProject || currentProjectManifest is not { } manifest ||
            Ag32SystemSupport.FindMain(root, manifest) is not { } main)
        {
            return;
        }
        if (Ag32PinMapping.Planner.HasChanges)
        {
            await SaveAg32PinPlanAsync(root, token);
        }
        var buffers = editorDocuments.Where(e => !Path.IsPathRooted(e.Source.RelativePath))
            .ToDictionary(e => e.Source.RelativePath, e => e.Buffer.Text, StringComparer.OrdinalIgnoreCase);
        var location = await services.Ag32PinPlanning.LocateCallbackAsync(root, main, callback, buffers, services.Files, token);
        if (root != projectDirectory)
        {
            return;
        }
        await OpenSourceAsync(location.Path, token);
        if (activeEditor?.Source.RelativePath != location.Path || SourceEditor.Text != location.Text)

        {
            throw new StudioXException("AG32_CALLBACK_STALE", "定位期间源码已变化，请再次点击编写回调。");
        }
        if (location.Append.Length > 0)
        {
            if (activeEditor.Source.IsReadOnly)
            {
                throw new StudioXException("AG32_CALLBACK", "用户入口文件当前只读。");
            }
            SourceEditor.Document.Insert(SourceEditor.Document.TextLength, location.Append);
        }
        SourceEditor.CaretOffset = location.Offset;
        SourceEditor.ScrollToLine(SourceEditor.TextArea.Caret.Line);
        SourceEditor.Focus();
    });

    private void ClearAg32PinPlan()
    {
        ag32PinPlanProject = null;
        if (Ag32PinMapping.ExistingPlanner is { Snapshot: not null } view)
        {
            view.Clear();
        }
    }

    private async Task RefreshAg32PinPlanAsync(string root, CancellationToken token, bool discardDraft = false)
    {
        var view = Ag32PinMapping.Planner;
        var timingRead = Task.Run(() => services.Ag32PinPlanning.ReadTimingAsync(root, token), token);
        bool KeepDraft() => !discardDraft && ag32PinPlanProject == root && view.HasChanges;
        var planRead = KeepDraft() ? null : services.Ag32PinPlanning.ReadAsync(root, token);
        if (planRead is not null)
        {
            await Task.WhenAll(planRead, timingRead);
        }
        var timing = await timingRead;
        token.ThrowIfCancellationRequested();
        if (projectDirectory != root)
        {
            return;
        }
        var path = currentProjectManifest?.PinMapping?.PinMapFile ?? currentProjectManifest?.Logic?.PinMapFile;
        var hasUnsavedText = path is not null && FindEditor(path)?.IsDirty == true;
        if (planRead is null || KeepDraft())
        {
            // 即使草稿是在磁盘读取期间创建的，也只更新时序提示，不覆盖用户编辑。
            view.SetTiming(timing, hasUnsavedText);
            return;
        }
        var snapshot = await planRead;
        if (!discardDraft && ag32PinPlanProject == root && view.Snapshot is { } previous &&
            previous.SourceSha256 == snapshot.SourceSha256 && previous.SourcePath == snapshot.SourcePath &&
            previous.DeviceId == snapshot.DeviceId && previous.TargetDevice == snapshot.TargetDevice &&
            previous.VerilogSignature == snapshot.VerilogSignature && previous.CanEdit == snapshot.CanEdit &&
            previous.Diagnostics.SequenceEqual(snapshot.Diagnostics))
        {
            view.SetTiming(timing, hasUnsavedText);
            return;
        }
        ag32PinPlanProject = root;
        view.SetSnapshot(snapshot);
        view.SetTiming(timing, hasUnsavedText);
        view.SetBusy(projectActionsBusy);
    }

    private async void ApplyAg32RecommendedClock_Click(object? sender, Ag32ClockRecommendation recommendation)
    {
        // RunAsync 会切换忙碌状态；先把用户点击的组合写入草稿，保存仍走原有冲突/散列检查。
        try
        {
            Ag32PinMapping.Planner.UseRecommendedClocks(recommendation);
        }
        catch (StudioXException error)
        {
            Log(error.ToString());
            Status.Text = error.Message;
            return;
        }
        await RunAsync(async token => await SaveAg32PinPlanAsync(RequireProject(), token));
    }

    private async void ReloadAg32PinPlan_Click(object? sender, EventArgs e) => await RunAsync(async token =>
    {
        await RefreshAg32PinPlanAsync(RequireProject(), token, discardDraft: true);
        Status.Text = "已从磁盘重新读取 AG32 引脚与时钟配置。";
    });

    private async void SaveAg32PinPlan_Click(object? sender, EventArgs e) => await RunAsync(async token =>
    {
        await SaveAg32PinPlanAsync(RequireProject(), token);
    });

    private Ag32PinPlanValues ReadAg32PinPlanValues()
    {
        var view = Ag32PinMapping.Planner;
        return new(view.GetAssignments(), view.GetClocks(), view.GetAnalog(), view.GetUarts(),
            view.GetBuses(), view.GetTimers(), view.GetSystemPeripherals());
    }

    private async Task SaveAg32PinPlanAsync(string root, CancellationToken token, Ag32PinPlanValues? imported = null,
        Ag32PinPlanSnapshot? previewSnapshot = null, Ag32InterconnectLink[]? links = null, Ag32SoftIp[]? ips = null,
        bool leavingProject = false)
    {
        var view = Ag32PinMapping.Planner;
        var snapshot = previewSnapshot ?? view.Snapshot;
        if (snapshot is null || ag32PinPlanProject != root)
        {
            throw new StudioXException("AG32_PIN_PLAN_PROJECT", "图形配置不属于当前工程，请重新读取 .ve。");
        }
        try
        {
            if (previewSnapshot != null && view.HasChanges)

            {
                throw new StudioXException("AG32_PIN_PLAN_DIRTY", "引脚映射有未保存的修改，请先处理引脚草稿，再应用当前配置。");
            }
            if (!leavingProject && links == null && InterconnectDocument is { HasDraft: true } or { Busy: true })

            {
                throw new StudioXException("AG32_INTERCONNECT", "片内互联有未完成的操作或草稿，请先处理后再修改引脚配置。");
            }
            if (FindEditor(snapshot.SourcePath)?.IsDirty == true)
            {
                throw new StudioXException("AG32_PIN_PLAN_DIRTY", "VE 编辑器有未保存内容；请先保存编辑器，并重新读取图形配置，避免覆盖文本修改。");
            }
            if (snapshot.VerilogSourcePath is not null && editorDocuments.Any(editor =>
                    editor.IsDirty && VerilogAssistanceService.Supports(editor.Source.RelativePath)))

            {
                throw new StudioXException("AG32_VERILOG_DRAFT", "Verilog 有未保存修改。请先保存源码并重新读取顶层端口。");
            }
            var values = links is null ? imported ?? ReadAg32PinPlanValues() : Ag32PinPlanValues.FromSnapshot(snapshot);
            if (currentProjectManifest is { } manifest && Ag32SystemSupport.FindMain(root, manifest) is { } entryPath
                && FindEditor(entryPath) is { IsDirty: true } entry)

            {
                await SaveEditorAsync(root, entry, token);
            }
            var result = links is not null
                ? await services.Ag32PinPlanning.ApplyInterconnectAsync(root, snapshot, links, token, ips)
                : await services.Ag32PinPlanning.ApplyAsync(root, snapshot,
                    values.Pins, values.Clocks, values.Analog, values.Uarts, values.Buses, values.Timers, values.System, token);
            if (projectDirectory != root)
            {
                return;
            }
            // 引脚、端口或时钟变化后，旧预览不能再作为新修改的起点。
            if (!leavingProject && links == null)
            {
                CloseAg32Tab(Ag32InterconnectTab);
            }
            if (imported == null)
            {
                CloseAg32Tab(Ag32ImportTab);
            }
            foreach (var (from, to) in result.MovedFiles)

            {
                RemapProjectDocuments(from, to);
            }
            foreach (var relative in result.UpdatedFiles)
            {
                if (FindEditor(relative) is { } editor)
                {
                    EditorSynchronizer.Apply(editor, await services.Files.ReadAsync(root, relative, token));
                }
            }
            var selected = SelectedProjectEntry?.RelativePath;
            await RefreshProjectTreeAsync(selected is not null ? result.MovedFiles.GetValueOrDefault(selected, selected) : null, token: token);
            view.ShowResult(result);
            try
            {
                await services.Intelligence.StartAsync(root, token);
                QueueLiveDiagnostics();
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Log("系统代码已生成，语言服务刷新失败：" + error);
            }
            await RefreshAg32PinMappingStatusAsync(token);
            Status.Text = "AG32 图形配置已保存并生成约束；顶部编译将重新生成映射镜像。";
            if (!string.IsNullOrWhiteSpace(result.ConverterDiagnostics))
            {
                Log("AG32 引脚约束转换：\n" + result.ConverterDiagnostics);
            }
        }
        catch (Exception error)
        {
            view.ShowFailure(error.Message);
            throw;
        }
    }

    private async void OpenAg32PinConstraint_Click(object? sender, string relative) => await RunAsync(async token =>
    {
        var root = RequireProject();
        if (ag32PinPlanProject != root || !(relative.StartsWith(".build/ag32-pin-plan/", StringComparison.Ordinal) || relative == ".build/ag32-mapping/logic_log.txt"))
        {
            throw new StudioXException("AG32_PIN_PLAN_PROJECT", "约束结果不属于当前引脚规划，请重新生成。");
        }
        await OpenSourceAsync(relative, token);
    });
}
