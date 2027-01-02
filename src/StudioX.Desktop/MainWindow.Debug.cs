namespace StudioX.Desktop;

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Document;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

public partial class MainWindow
{
    private DebugToolsView DebugTools => services.Debugger.MonitorSession is null ? GeneralDebugTools : Mon51Tools.SourceTools;
    private DebugMargin? debugMargin;
    private bool debugUiQueued, projectActionsBusy;
    private DebugState? lastStatusDebugState;
    private string? lastStatusDebugReason;
    private Task debugNavigationTask = Task.CompletedTask;
    private DebugSnapshot? lastDebugSnapshot;
    private readonly Dictionary<string, (EditorDocumentSession Session, TextAnchor Anchor)> debugAnchors = [];
    private readonly DispatcherTimer breakpointSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };

    private void InitializeDebugger()
    {
        debugMargin = new DebugMargin { ToolTip = "单击设置 / 删除断点 (F9)" };
        SourceEditor.TextArea.LeftMargins.Insert(0, debugMargin);
        debugMargin.ToggleRequested += line => _ = ToggleBreakpointAsync(line);
        debugMargin.SettingsRequested += line => EditCurrentBreakpoint(line);
        debugMargin.RunToCursorRequested += line => RunToCursor(line);
        SourceEditor.TextArea.Caret.PositionChanged += (_, _) => UpdateCurrentBreakpointCommand();
        services.Debugger.Changed += QueueDebugUpdate;
        services.Debugger.Output += message => _ = Dispatcher.BeginInvoke(() =>
        {
            DebugTools.AppendOutput(message);
            Mon51Tools.AppendOutput(message);
        });
        Mon51Tools.MemoryRequested += (space, address, count) => _ = RunAsync(async token =>
        {
            if (services.Debugger.MonitorSession is { } monitor)
            {
                Mon51Tools.SetMemory(space, address, await monitor.ReadMemoryAsync(space, address, count, token));
            }
        });
        Mon51Tools.AddBreakpointRequested += address => _ = RunAsync(token => services.Debugger.MonitorSession!.AddBreakpointAsync(address, token));
        Mon51Tools.RemoveBreakpointRequested += address => _ = RunAsync(token => services.Debugger.MonitorSession!.RemoveBreakpointAsync(address, token));
        Mon51Tools.PcRequested += address => _ = RunAsync(token => services.Debugger.MonitorSession!.SetPcAsync(address, token));
        Mon51Tools.SymbolsRequested += () => _ = RunAsync(async token =>
        {
            await services.Debugger.LoadMon51SymbolsAsync(token);
            Mon51Tools.ShowSourceTools();
        });
        Mon51Tools.InstructionRequested += () => _ = RunAsync(token => services.Debugger.MonitorSession!.StepInstructionAsync(token));
        Mon51Tools.SourceStepChanged += enabled =>
        {
            if (services.Debugger.MonitorSession is { } monitor)
            {
                monitor.SourceStepping = enabled;
                UpdateDebugControls();
            }
        };
        Mon51Tools.MemoryWriteRequested += (space, address, bytes) => _ = RunAsync(token => services.Debugger.MonitorSession!.WriteMemoryAsync(space, address, bytes, token));
        Mon51Tools.RegisterWriteRequested += (register, value) => _ = RunAsync(token => services.Debugger.MonitorSession!.SetRegisterAsync(register, value, token));
        Mon51Tools.VariableWriteRequested += (expression, value) => _ = RunAsync(token => services.Debugger.MonitorSession!.SetVariableAsync(expression, value, token));
        services.Debugger.BreakpointLog += message => _ = Dispatcher.BeginInvoke(() => DebugTools.AppendBreakpointLog(message));
        GeneralDebugTools.PicMemoryWriteRequested += address =>
        {
            if (!services.Debugger.IsPicDebug || services.Debugger.State != DebugState.Stopped)
            {
                return;
            }
            var dialog = new PicMemoryWriteWindow(address) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                _ = RunAsync(token => services.Debugger.WritePicFileRegistersAsync(dialog.Address, dialog.Bytes, token));
            }
        };
        foreach (var view in new[] { GeneralDebugTools, Mon51Tools.SourceTools })
        {
            view.FrameSelected += level => _ = RunAsync(async token =>
            {
                await services.Debugger.RefreshAsync(level, token);
                await NavigateSelectedDebugFrameAsync();
            });
            view.WatchChanged += (expression, remove) => _ = RunAsync(token => services.Debugger.ChangeWatchAsync(expression, remove, token));
            view.BreakpointChanged += (id, enabled) => _ = RunAsync(token => services.Debugger.ChangeBreakpointAsync(id, enabled, token));
            view.BreakpointSettings += id =>
            {
                var point = services.Debugger.Breakpoints.FirstOrDefault(b => b.Id == id && !b.SessionOnly);
                if (point is not null)
                {
                    _ = EditBreakpointSettingsAsync(point.File, point.Line, point);
                }
            };
            view.Navigate += location => _ = RunAsync(token => NavigateDebugSourceAsync(location, token));
            view.DisassemblyRequested += address => debugDisassemblyTask = ReadDebugDisassemblyAsync(address);
            view.FreeRtosRequested += () => debugRtosTask = ReadDebugFreeRtosAsync();
            view.FreeRtosView.CancelRequested += CancelFreeRtosRead;
            view.MemoryRequested += address => _ = RunAsync(async token =>
            {
                if (!uint.TryParse(address.Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
                {
                    throw new StudioXException("DEBUG_MEMORY", "请输入合法的十六进制地址。");
                }
                DebugTools.SetMemory(value, await services.Debugger.ReadMemoryAsync(value, token));
            });
        }
        if (sourceContextMenu is { } menu)
        {
            var toggle = new MenuItem { Header = "设置 / 删除断点", InputGestureText = "F9" };
            toggle.Click += DebugBreakpoint_Click;
            menu.Items.Insert(0, toggle);
            var enable = new MenuItem { Header = "启用 / 禁用断点", InputGestureText = "Ctrl+F9" };
            enable.Click += DebugEnableBreakpoint_Click;
            menu.Items.Insert(1, enable);
            menu.Items.Insert(2, new Separator());
            var settings = new MenuItem { Header = "条件 / 日志 / 临时断点…", InputGestureText = "Shift+F9" };
            settings.Click += DebugBreakpointSettings_Click;
            menu.Items.Insert(2, settings);
            var runTo = new MenuItem { Header = "运行到光标", InputGestureText = "Ctrl+F10" };
            runTo.Click += DebugRunToCursor_Click;
            menu.Items.Insert(3, runTo);
            SourceEditor.PreviewMouseRightButtonDown += (_, e) =>
            {
                var position = SourceEditor.GetPositionFromPoint(e.GetPosition(SourceEditor));
                if (position is { } p)
                {
                    SourceEditor.TextArea.Caret.Position = p;
                }
            };
            // 菜单打开期间也可能收到运行、暂停或断开通知。
            toggle.SetBinding(IsEnabledProperty, new Binding(nameof(IsEnabled)) { Source = DebugSourceBreakpointMenu });
            enable.SetBinding(IsEnabledProperty, new Binding(nameof(IsEnabled)) { Source = DebugSourceEnableMenu });
            settings.SetBinding(IsEnabledProperty, new Binding(nameof(IsEnabled)) { Source = DebugSourceSettingsMenu });
            runTo.SetBinding(IsEnabledProperty, new Binding(nameof(IsEnabled)) { Source = DebugRunToMenu });
        }
        breakpointSaveTimer.Tick += async (_, _) =>
        {
            breakpointSaveTimer.Stop();
            try
            {
                await PersistBreakpointLinesAsync();
            }
            catch (Exception ex)
            {
                Log(ex.ToString());
                Status.Text = "断点位置保存失败：" + ex.Message;
            }
        };
        RefreshDebugUi();
    }
    private void QueueDebugUpdate()
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (closed || debugUiQueued)
            {
                return;
            }
            debugUiQueued = true;
            _ = Dispatcher.BeginInvoke(async () =>
            {
                debugUiQueued = false;
                if (closed)
                {
                    return;
                }
                RefreshDebugUi();
                if (services.Debugger.State == DebugState.Stopped && services.Debugger.Snapshot != lastDebugSnapshot)
                {
                    lastDebugSnapshot = services.Debugger.Snapshot;
                    debugNavigationTask = NavigateSelectedDebugFrameAsync();
                    try
                    {
                        await debugNavigationTask;
                    }
                    catch (Exception ex)
                    {
                        DebugTools.AppendOutput(ex.ToString());
                    }
                }
            }, DispatcherPriority.Background);
        });
    }
    private void RefreshDebugUi()
    {
        if (DebugTools is null)
        {
            return;
        }
        var debug = services.Debugger;
        GeneralDebugTools.ConfigurePic(IsPicProject);
        var state = debug.State;
        UpdateDebugDiagnosticState();
        if (!debug.IsActive)
        {
            if (RegistersTab.Visibility == Visibility.Visible || DebugTab.Visibility == Visibility.Visible)
            {
                HideDebugLayout();
            }
        }
        else if (RegistersTab.Visibility != Visibility.Visible || DebugTab.Visibility != Visibility.Visible)
        {
            ShowDebugLayout();
        }
        var stopped = state == DebugState.Stopped;
        var running = state == DebugState.Running;
        DebugStateText.Text = debug.Reason;
        var stateChanged = lastStatusDebugState != state || lastStatusDebugReason != debug.Reason;
        lastStatusDebugState = state;
        lastStatusDebugReason = debug.Reason;
        // 异步运行/暂停通知也要更新底部状态；结束与失败的详细结果由命令处理器显示。
        if (stateChanged && debug.IsActive)
        {
            Status.Text = debug.Reason;
        }
        var target = debug.IsActive && debug.IsHardware ? debug.HardwareTarget :
            downloadConfiguration is { } configuration ? DebugTargetProfile.Find(configuration.Device) : null;
        RegisterTitle.Text = debug.MonitorSession is not null ? "8051 寄存器" : target?.RegisterTitle ?? "目标寄存器";
        RegisterHint.Text = running ? "运行中 · 上次暂停快照" : debug.IsActive ? (debug.IsHardware ? "实机读数 · 变化值高亮" : "模拟数据 · 变化值高亮") : "暂停后读取";
        DebugModeBadge.Text = debug.IsActive ? (debug.IsHardware ? "实机 · " + debug.HardwareTargetName : "离线模拟 · 未连接芯片") : "未连接调试目标";
        RegisterGrid.ItemsSource = debug.Snapshot.Registers;
        RegisterGrid.Opacity = running ? .55 : 1;
        DebugTools.FreeRtosView.SetProject(debug.ProjectDirectory);
        if (state != DebugState.Stopped)
        {
            CancelFreeRtosRead();
        }
        GeneralDebugTools.Visibility = debug.MonitorSession is null ? Visibility.Visible : Visibility.Collapsed;
        Mon51Tools.Visibility = debug.MonitorSession is null ? Visibility.Collapsed : Visibility.Visible;
        if (debug.MonitorSession is { } monitor)
        {
            Mon51Tools.Refresh(monitor, projectActionsBusy);
        }
        else
        {
            DebugTools.Refresh(debug.Snapshot, debug.Breakpoints, debug.Watches, state, debug.IsHardware);
        }
        UpdateBreakpointAnchors();
        UpdateDebugControls();
        RefreshDebugMarkers();
        if (activeEditor is not null)
        {
            SourceEditor.IsReadOnly = activeEditor.Source.IsReadOnly || debug.IsActive;
        }
    }
    private string? HardwareDebugUnavailable => downloadConfiguration?.NeedsBoardBinding == true ? BoardBindingHint
        : currentProjectManifest is { Kind: ProjectKind.CubeMx or ProjectKind.Vendor } project
        ? downloadConfiguration is { } configuration
            ? OpenOcdDebugPlanner.Stm32ProbeUnavailableMessage(configuration.Options)
            : OpenOcdService.UnavailableMessage(project)
        : null;

    private bool SourceDebugUnsupported => currentProjectManifest is not null && (!ProjectCapabilities.For(currentProjectManifest).Debug ||
        downloadConfiguration is { NeedsBoardBinding: false } config && DebugTargetProfile.Find(config.Device) is null);

    private void UpdateDebugControls()
    {
        if (DebugStartButton is null)
        {
            return;
        }
        var debug = services.Debugger;
        var idle = !projectActionsBusy;
        var hardwareUnavailable = debug.IsActive ? null : HardwareDebugUnavailable;
        var sourceDebugUnsupported = SourceDebugUnsupported;
        var mon51Unsupported = IsStcSdccProject && sourceDebugUnsupported;
        var addressDebug = IsStcSdccProject || debug.MonitorSession is not null;
        DebugTopMenu.Visibility = DebugStartButton.Visibility = sourceDebugUnsupported && !mon51Unsupported && !debug.IsActive ? Visibility.Collapsed : Visibility.Visible;
        if (debugMargin is not null)
        {
            debugMargin.Visibility = sourceDebugUnsupported ? Visibility.Collapsed : Visibility.Visible;
        }
        var stopped = debug.State == DebugState.Stopped && idle;
        DebugStartButton.IsEnabled = DebugStartMenu.IsEnabled = idle &&
            (debug.IsActive || hardwareUnavailable is null && !sourceDebugUnsupported && (debug.State == DebugState.Faulted ||
             (projectDirectory is not null && (supportsDownload || IsStcSdccProject || IsPicProject))));
        ShowDebugMenu.IsEnabled = debug.IsActive;
        ShowFreeRtosMenu.IsEnabled = debug.IsActive && !addressDebug;
        DebugContinueButton.IsEnabled = DebugContinueMenu.IsEnabled = stopped;
        DebugOverButton.IsEnabled = DebugOverMenu.IsEnabled = stopped;
        DebugIntoButton.IsEnabled = DebugIntoMenu.IsEnabled = stopped;
        DebugOutButton.IsEnabled = DebugOutMenu.IsEnabled = stopped && debug.Snapshot.Frames.Length > 1;
        DebugPauseButton.IsEnabled = DebugPauseMenu.IsEnabled = debug.State == DebugState.Running && (idle || addressDebug);
        DebugResetButton.IsEnabled = DebugRefreshButton.IsEnabled = stopped;
        DebugStopButton.IsEnabled = IsPicProject && debug.State == DebugState.Starting || idle && (debug.IsActive || debug.State == DebugState.Faulted);
        UpdateBreakpointCommands();
        foreach (var item in new[] { ShowFreeRtosMenu, DebugPeripheralMenu })
        {
            item.Visibility = addressDebug || IsPicProject ? Visibility.Collapsed : Visibility.Visible;
        }
        // 侧栏和“更多”不在调试菜单内，需要同步上级菜单和绘图项的可见性。
        DebugPlotMenu.Visibility = OpenOcdPlotRailButton.Visibility = MoreOpenOcdPlotMenu.Visibility =
            addressDebug || IsPicProject ? Visibility.Collapsed : DebugTopMenu.Visibility;
        DebugOverButton.Visibility = DebugOutButton.Visibility = DebugOverMenu.Visibility = DebugOutMenu.Visibility = Visibility.Visible;
        var sourceSteps = debug.MonitorSession is { HasSymbols: true, SourceStepping: true };
        DebugIntoLabel.Text = addressDebug && !sourceSteps ? "指令单步" : "进入";
        DebugIntoMenu.Header = addressDebug && !sourceSteps ? "指令单步" : "单步进入";
        DebugIntoButton.ToolTip = addressDebug && !sourceSteps ? "执行一条 8051 指令 (F11)" : "单步进入 (F11)";
        DebugResetLabel.Text = addressDebug ? "逻辑复位" : "复位";
        DebugResetButton.ToolTip = addressDebug ? "设置监控逻辑复位入口并暂停；不复位外设、不擦写程序" : "复位并暂停目标";
        var teaching = TeachingSimulatorTarget.Supports(currentProjectManifest);
        DebugStartLabel.Text = teaching ? "示教平台调试" : "调试";
        DebugStartMenu.Header = teaching ? "启动 / 结束示教平台调试（需运行示教平台）" : "启动 / 结束调试";
        DebugStartButton.ToolTip = DebugStartMenu.ToolTip = teaching ? "需要在本电脑运行单片机示教平台；调试 STC89C52RC 软件模型，不连接实物串口 (Ctrl+F5)"
            : mon51Unsupported ? Mon51UnavailableMessage
            : hardwareUnavailable is not null ? hardwareUnavailable
            : !debug.IsActive && currentProjectManifest?.Kind is ProjectKind.CubeMx or ProjectKind.Vendor ? "保存并编译，使用 GDB 检查源码符号，再连接探针并校验板上固件。调试不会自动下载 (Ctrl+F5)"
            : addressDebug ? "使用下载串口和波特率，先握手；成功后编译并更新用户程序，失败则制作仿真监控；再次点击结束调试" : "启动 / 结束调试";
        ToolTipService.SetShowOnDisabled(DebugStartButton, true);
        ToolTipService.SetShowOnDisabled(DebugStartMenu, true);
        var available = projectDirectory is not null && idle && !debug.IsActive;
        OpenConfigurationButton.IsEnabled = available && OpenConfigurationButton.Visibility == Visibility.Visible;
        GitGraph.SnapshotsButton.IsEnabled = GitSnapshotsMenu.IsEnabled = idle && graphicalRoot != null;
        GitSnapshotsHost.IsEnabled = idle;
        BuildButton.IsEnabled = BuildMenu.IsEnabled = available && ProjectCapabilities.For(currentProjectManifest).Build;
        VerilogSynthesisButton.IsEnabled = VerilogSynthesisMenu.IsEnabled = available && currentProjectManifest?.Logic is not null;
        // 工程状态与调试状态都会刷新这里。未绑定时仍允许进入设置，不能启动下载。
        DownloadButton.IsEnabled = DownloadMenu.IsEnabled = available && supportsDownload && downloadConfiguration?.NeedsBoardBinding != true &&
            (!IsMicroPythonProject || !MicroPythonPanel.IsBusy);
        DownloadProbePicker.IsEnabled = DownloadSettingsButton.IsEnabled = DownloadSettingsMenu.IsEnabled = available && supportsDownload;
        UpdateBuildSettingsControls();
        UpdateEspressifModuleControls();
    }
    private void ShowDebugLayout()
    {
        RegistersTab.Visibility = Visibility.Visible;
        DebugTab.Visibility = Visibility.Visible;
        DebugToolbar.Visibility = Visibility.Visible;
        ShowLeftPanel(search: false);
        LeftToolTabs.SelectedItem = RegistersTab;
        ShowBottom(2, Math.Clamp(ActualHeight * .31, 220, 300));
    }
    private void HideDebugLayout()
    {
        if (LeftToolTabs.SelectedItem == RegistersTab)
        {
            LeftToolTabs.SelectedIndex = 0;
        }
        if (BottomTabs.SelectedItem == DebugTab)
        {
            BottomTabs.SelectedIndex = 0;
        }
        RegistersTab.Visibility = DebugTab.Visibility = DebugToolbar.Visibility = Visibility.Collapsed;
    }
    private void ShowDebug_Click(object sender, RoutedEventArgs e)
    {
        if (!services.Debugger.IsActive)
        {
            return;
        }
        ShowDebugLayout();
        RefreshDebugUi();
    }
    private async void DebugStart_Click(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (services.Debugger.IsActive)
        {
            var monitorSession = services.Debugger.MonitorSession is not null;
            await services.Debugger.StopAsync();
            Status.Text = monitorSession ? services.Debugger.Reason : "调试已结束，烧录器已释放。";
            return;
        }
        if (services.Debugger.State == DebugState.Faulted)
        {
            await services.Debugger.StopAsync();
        }
        if (IsStcSdccProject)
        {
            if (TeachingSimulatorTarget.Supports(currentProjectManifest))
            {
                await StartTeachingDebugAsync(token);
            }
            else
            {
                await StartMon51DebugAsync(token);
            }
            return;
        }
        if (IsPicProject)
        {
            await StartPicDebugAsync(RequireProject(), token);
            return;
        }
        if (projectDirectory is null)
        {
            throw new StudioXException("DEBUG_PROJECT", "请先打开支持调试的工程并选择烧录器。目录内 STM32 使用 ST-Link 或 DAP，AG32 使用 DAP-Link 或 J-Link（V9 及以上），CH32V203 / V307 与 CH592 / CH595 使用 WCH-Link，RP2350 使用 DAP 和包含调试配置的器件包。");
        }
        var configuration = await services.Downloads.ConfigurationAsync(RequireProject(), token)
            ?? throw new StudioXException("DEBUG_TARGET", currentProjectManifest is { Kind: ProjectKind.CubeMx or ProjectKind.Vendor } imported
                ? OpenOcdService.UnavailableMessage(imported) : "当前工程缺少调试配置。");
        ApplyDownloadConfiguration(configuration);
        if (configuration.NeedsBoardBinding)
        {
            Status.Text = BoardBindingHint;
            return;
        }
        var selectedProbe = OpenOcdDebugPlanner.ResolveProbe(configuration);
        await SaveAllSourcesAsync(RequireProject(), token);
        await PersistBreakpointLinesAsync();
        var build = await BuildWithSummaryAsync(RequireProject(), token);
        if (!build.Success)
        {
            Status.Text = "编译失败，未连接调试目标。";
            return;
        }
        if (!await EnsureVendorDriverAsync(configuration, token))
        {
            return;
        }
        Status.Text = "准备实机调试：核对源码、ELF 与内置工具…";
        var project = RequireProject();
        var allowHla = OpenOcdDebugPlanner.SupportsStLinkHla(configuration);
        var target = configuration.Device.Id + " · " + selectedProbe.DisplayName;
        if (configuration.BoundBoard is { } board)

        {
            target += " · 绑定芯片 " + board;
        }
        else if (currentProjectManifest?.Kind == ProjectKind.Vendor)

        {
            target += " · 连接前请核对完整丝印，芯片标识可能由多个型号共用";
        }
        if (Stm32SwdPolicy.Applies(configuration))
        {
            target += $" · SWD {OpenOcdDebugPlanner.DebugSpeedKhz(configuration)} kHz";
        }
        var dialog = new DebugConnectionWindow(services.DebugLaunch, target,
            Stm32SwdPolicy.SupportsReset(configuration),
            async (reset, hla, cancel) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancel);
                await services.DebugLaunch.StartAsync(project, reset, linked.Token, useStLinkHla: hla, expected: configuration);
            }, allowStLinkHla: allowHla)
        {
            Owner = this
        };
        dialog.ShowDialog();
        if (services.Debugger.State != DebugState.Stopped)
        {
            return;
        }
        await NavigateSelectedDebugFrameAsync();
        Status.Text = services.Debugger.Reason;
    });
    private async void DebugStop_Click(object sender, RoutedEventArgs e)
    {
        if (IsPicProject && services.Debugger.State == DebugState.Starting && operationCancellation is not null)
        {
            operationCancellation.Cancel();
            Status.Text = "正在取消 PIC 调试启动；已开始写入时会先恢复原程序。";
            return;
        }
        await RunAsync(async _ =>
        {
            CancelFreeRtosRead();
            var monitorSession = services.Debugger.MonitorSession is not null;
            await services.Debugger.StopAsync();
            Status.Text = monitorSession ? services.Debugger.Reason : "调试已结束，烧录器已释放。";
        });
    }
    private void DebugContinue_Click(object sender, RoutedEventArgs e) => RunDebugAction(DebugAction.Continue);
    private void DebugPause_Click(object sender, RoutedEventArgs e)
    {
        if (services.Debugger.MonitorSession?.RequestStepPause() == true)
        {
            return;
        }
        RunDebugAction(DebugAction.Pause);
    }
    private void DebugInto_Click(object sender, RoutedEventArgs e) => RunDebugAction(DebugAction.StepInto);
    private void DebugOver_Click(object sender, RoutedEventArgs e) => RunDebugAction(DebugAction.StepOver);
    private void DebugOut_Click(object sender, RoutedEventArgs e) => RunDebugAction(DebugAction.StepOut);
    private void DebugReset_Click(object sender, RoutedEventArgs e) => RunDebugAction(DebugAction.Reset);
    private void RunDebugAction(DebugAction action)
    {
        // 调试器通知由调度器异步刷新，输入可能先于工具栏的禁用状态到达。
        var debug = services.Debugger;
        if (projectActionsBusy || debug.State != (action == DebugAction.Pause ? DebugState.Running : DebugState.Stopped) ||
            action == DebugAction.StepOut && debug.Snapshot.Frames.Length < 2)
        {
            return;
        }
        CancelFreeRtosRead();
        _ = RunAsync(token => debug.ExecuteAsync(action, token));
    }
    private async void DebugRefresh_Click(object sender, RoutedEventArgs e) => await RunAsync(token => services.Debugger.RefreshAsync(token: token));
    private void DebugBreakpoint_Click(object sender, RoutedEventArgs e) => _ = ToggleBreakpointAsync(SourceEditor.TextArea.Caret.Line);
    private void DebugBreakpointSettings_Click(object sender, RoutedEventArgs e) => EditCurrentBreakpoint(SourceEditor.TextArea.Caret.Line);
    private void DebugRunToCursor_Click(object sender, RoutedEventArgs e) => RunToCursor(SourceEditor.TextArea.Caret.Line);
    private void RunToCursor(int line)
    {
        if (!CanEditBreakpoints || services.Debugger.State != DebugState.Stopped)
        {
            return;
        }
        var file = activeDocument!.RelativePath;
        _ = RunAsync(token => services.Debugger.RunToCursorAsync(file, line, token));
    }
    private SourceBreakpoint? BreakpointAtViewLine(string file, int line) => services.Debugger.Breakpoints.FirstOrDefault(b => !b.SessionOnly &&
        ((b.BoundLocation is { } bound && bound.File.Equals(file, StringComparison.OrdinalIgnoreCase) && bound.Line == line) ||
         (b.File.Equals(file, StringComparison.OrdinalIgnoreCase) &&
          (debugAnchors.TryGetValue(b.Id, out var a) && !a.Anchor.IsDeleted ? a.Anchor.Line : b.Line) == line)));
    private void EditCurrentBreakpoint(int line)
    {
        if (!CanEditBreakpoints)
        {
            return;
        }
        var file = activeDocument!.RelativePath;
        _ = EditBreakpointSettingsAsync(file, line, BreakpointAtViewLine(file, line));
    }
    private Task EditBreakpointSettingsAsync(string file, int line, SourceBreakpoint? point) => RunAsync(async token =>
    {
        await PersistBreakpointLinesAsync();
        var dialog = new BreakpointWindow(file, line, point is null ? new() : BreakpointOptions.From(point)) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Options is not { } options)
        {
            return;
        }
        var savedLine = point is null ? line : services.Debugger.Breakpoints.FirstOrDefault(b => b.Id == point.Id)?.Line ?? line;
        await services.Debugger.ConfigureBreakpointAsync(file, savedLine, options, token);
        if (services.Debugger.IsActive)
        {
            ShowBottom(2);
            if (services.Debugger.MonitorSession is not null)
            {
                Mon51Tools.ShowSourceTools();
            }
            DebugTools.ShowBreakpoints();
        }
        RefreshDebugUi();
        Status.Text = "断点设置已保存。";
    });
    private async Task ToggleBreakpointAsync(int line)
    {
        if (!CanEditBreakpoints)
        {
            return;
        }
        var file = activeDocument!.RelativePath;
        var existing = BreakpointAtViewLine(file, line);
        await RunAsync(async token =>
        {
            await PersistBreakpointLinesAsync();
            if (existing is not null)
            {
                await services.Debugger.ChangeBreakpointAsync(existing.Id, null, token);
            }
            else
            {
                await services.Debugger.ToggleBreakpointAsync(file, line, token);
            }
            RefreshDebugUi();
            if (existing is null && services.Debugger.Breakpoints.FirstOrDefault(b => b.File.Equals(file, StringComparison.OrdinalIgnoreCase) && b.Line == line) is { BoundLocation: { } location } &&
                (!location.File.Equals(file, StringComparison.OrdinalIgnoreCase) || location.Line != line))
            {
                Status.Text = $"断点请求 {file}:{line}，实际绑定 {location.File}:{location.Line}；请求处显示空心标记。逐行调试可使用 -O0 / -g3 重新编译下载。";
            }
        });
    }
    private async void DebugEnableBreakpoint_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditBreakpoints)
        {
            return;
        }
        var point = BreakpointAtViewLine(activeDocument!.RelativePath, SourceEditor.TextArea.Caret.Line);
        if (point is not null)
        {
            await RunAsync(token => services.Debugger.ChangeBreakpointAsync(point.Id, !point.Enabled, token));
        }
    }
    private bool CanEditBreakpoints => !projectActionsBusy && projectDirectory is not null && currentProjectManifest is not null && !SourceDebugUnsupported &&
        services.Debugger.MonitorSession is not { HasSymbols: false } && activeDocument is not null && IsActiveSourceTab &&
        !Path.IsPathRooted(activeDocument.RelativePath) && CodeLanguage.ForFile(activeDocument.RelativePath) is "C" or "C++" &&
        (services.Debugger.State == DebugState.Stopped || !services.Debugger.IsActive);

    private void UpdateBreakpointCommands()
    {
        var editable = CanEditBreakpoints;
        var runTo = editable && services.Debugger.State == DebugState.Stopped;
        DebugSourceBreakpointMenu.IsEnabled = DebugSourceSettingsMenu.IsEnabled = editable;
        DebugRunToMenu.IsEnabled = runTo;
        UpdateCurrentBreakpointCommand();
        if (debugMargin is not null)
        {
            debugMargin.CanEdit = editable;
            debugMargin.CanRunToCursor = runTo;
        }
    }

    private void UpdateCurrentBreakpointCommand()
    {
        DebugSourceEnableMenu.IsEnabled = DebugSourceBreakpointMenu.IsEnabled && activeDocument is { } source &&
            BreakpointAtViewLine(source.RelativePath, SourceEditor.TextArea.Caret.Line) is not null;
    }

    private async Task NavigateSelectedDebugFrameAsync()
    {
        var snapshot = services.Debugger.Snapshot;
        if (services.Debugger.State != DebugState.Stopped)
        {
            return;
        }
        var frame = snapshot.Frames.FirstOrDefault(f => f.Level == snapshot.SelectedFrame);
        if (frame is not null && frame.Line > 0)
        {
            await NavigateDebugSourceAsync(new(frame.File, frame.Line), CancellationToken.None);
        }
        else if (frame is not null)
        {
            DebugTools.ShowDisassembly();
        }
        RefreshDebugMarkers();
    }
    private async Task NavigateDebugSourceAsync(SourceLocation location, CancellationToken token)
    {
        var root = projectDirectory;
        if (root is null)
        {
            return;
        }
        var relative = Path.IsPathRooted(location.File) ? Path.GetRelativePath(root, location.File).Replace('\\', '/') : location.File;
        if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
        {
            Status.Text = "当前栈帧位于工程外部：" + location.File;
            if (services.Debugger.State == DebugState.Stopped)
            {
                DebugTools.ShowDisassembly();
            }
            return;
        }
        _ = PathBoundary.Resolve(root, relative);
        if (!services.Files.FileExists(root, relative))
        {
            Status.Text = "调试源码不存在：" + relative;
            if (services.Debugger.State == DebugState.Stopped)
            {
                DebugTools.ShowDisassembly();
            }
            return;
        }
        var existing = FindEditor(relative);
        if (existing is null)
        {
            var source = await services.Files.ReadAsync(root, relative, token);
            if (root != projectDirectory || closing)
            {
                return;
            }
            // 两个暂停通知可能同时等待磁盘；不可重建已打开的文档和撤销栈。
            existing = FindEditor(relative) ?? AddEditor(source);
        }
        ShowDocument(existing.Tab);
        await Dispatcher.InvokeAsync(() =>
        {
        }, DispatcherPriority.Loaded);
        if (root != projectDirectory || activeEditor != existing || closing)
        {
            return;
        }
        var line = Math.Clamp(location.Line, 1, SourceEditor.Document.LineCount);
        SourceEditor.TextArea.Caret.Line = line;
        SourceEditor.TextArea.Caret.Column = 1;
        SourceEditor.ScrollTo(line, 1);
        RefreshDebugMarkers();
    }
    private void RefreshDebugMarkers()
    {
        if (debugMargin is null)
        {
            return;
        }
        var path = activeDocument?.RelativePath;
        var debug = services.Debugger;
        debugMargin.RelocatedRequests = debug.Breakpoints.Where(b => b.File.Equals(path, StringComparison.OrdinalIgnoreCase) &&
            b.BoundLocation is { } bound && (!bound.File.Equals(b.File, StringComparison.OrdinalIgnoreCase) || bound.Line != b.Line))
            .Select(b => b with { Line = debugAnchors.TryGetValue(b.Id, out var anchor) && !anchor.Anchor.IsDeleted ? anchor.Anchor.Line : b.Line }).ToArray();
        debugMargin.Breakpoints = debug.Breakpoints.Where(b => (b.BoundLocation?.File ?? b.File).Equals(path, StringComparison.OrdinalIgnoreCase)).Select(b =>
            b with
            {
                Line = b.BoundLocation?.Line ?? (debugAnchors.TryGetValue(b.Id, out var a) && !a.Anchor.IsDeleted ? a.Anchor.Line : b.Line)
            }).ToArray();
        var current = debug.Snapshot.Frames.FirstOrDefault(f => f.Level == 0);
        var selected = debug.Snapshot.Frames.FirstOrDefault(f => f.Level == debug.Snapshot.SelectedFrame);
        debugMargin.ExecutionLine = debug.State == DebugState.Stopped && current is not null && current.File == path ? current.Line : null;
        debugMargin.SelectedLine = debug.State == DebugState.Stopped && selected is not null && selected.File == path && selected.Level > 0 ? selected.Line : null;
        debugMargin.Refresh();
    }
    private void UpdateBreakpointAnchors()
    {
        foreach (var id in debugAnchors.Keys.ToArray())
        {
            if (!services.Debugger.Breakpoints.Any(b => b.Id == id) || !editorDocuments.Contains(debugAnchors[id].Session))
            {
                debugAnchors.Remove(id);
            }
        }
        foreach (var b in services.Debugger.Breakpoints)
        {
            if (debugAnchors.ContainsKey(b.Id) || FindEditor(b.File) is not { } session || b.Line > session.Buffer.LineCount)
            {
                continue;
            }
            var anchor = session.Buffer.CreateAnchor(session.Buffer.GetLineByNumber(b.Line).Offset);
            anchor.MovementType = AnchorMovementType.AfterInsertion;
            anchor.SurviveDeletion = true;
            debugAnchors[b.Id] = (session, anchor);
        }
    }
    private Task PersistBreakpointLinesAsync()
    {
        breakpointSaveTimer.Stop();
        // 内存中跟随编辑，但只把已保存文件的位置落盘，放弃编辑不会留下偏移后的断点。
        var lines = debugAnchors.Where(p => !p.Value.Anchor.IsDeleted && !p.Value.Session.IsDirty).ToDictionary(p => p.Key, p => p.Value.Anchor.Line);
        if (!services.Debugger.Breakpoints.Any(b => lines.TryGetValue(b.Id, out var line) && b.Line != line))
        {
            return Task.CompletedTask;
        }
        return services.Debugger.UpdateLinesAsync(lines);
    }
    private void DebugSourceChanged()
    {
        RefreshDebugMarkers();
        if (changingEditor || services.Debugger.IsActive)
        {
            return;
        }
        breakpointSaveTimer.Stop();
        breakpointSaveTimer.Start();
    }
    private void EnsureNoActiveDebug()
    {
        if (services.Debugger.IsActive)
        {
            throw new StudioXException("DEBUG_BUSY", "请先结束调试，再编译或下载。");
        }
    }
    private bool HandleDebugKey(KeyEventArgs e) => HandleDebugKey(e, Keyboard.Modifiers);

    private bool HandleDebugKey(KeyEventArgs e, ModifierKeys mods)
    {
        var active = services.Debugger.IsActive;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var item = (key, mods) switch
        {
            (Key.F9, ModifierKeys.None) => DebugSourceBreakpointMenu,
            (Key.F9, ModifierKeys.Shift) => DebugSourceSettingsMenu,
            (Key.F9, ModifierKeys.Control) => DebugSourceEnableMenu,
            (Key.F5, ModifierKeys.Control) => DebugStartMenu,
            (Key.F5, ModifierKeys.None) when active => DebugContinueMenu,
            (Key.F10, ModifierKeys.None) when active => DebugOverMenu,
            (Key.F10, ModifierKeys.Control) when active => DebugRunToMenu,
            (Key.F11, ModifierKeys.None) when active => DebugIntoMenu,
            (Key.F11, ModifierKeys.Control) when active => DebugOutMenu,
            _ => null
        };
        if (item is null)
        {
            return false;
        }
        // 禁用时仍消费会话快捷键，避免运行中的 F5 落入工程树刷新等其它命令。
        e.Handled = true;
        if (item.IsEnabled)
        {
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        }
        else if (item == DebugStartMenu)
        {
            if (IsStcSdccProject && !ProjectCapabilities.For(currentProjectManifest).Debug)
            {
                Status.Text = Mon51UnavailableMessage;
            }
            else if (!projectActionsBusy && HardwareDebugUnavailable is { } reason)
            {
                Status.Text = reason;
            }
        }
        return true;
    }
}
