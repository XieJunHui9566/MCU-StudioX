namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Engine.Debugging;

public partial class MainWindow
{
    private void PressDebugShortcut(Key key, ModifierKeys modifiers = ModifierKeys.None)
    {
        var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        if (!HandleDebugKey(input, modifiers) || !input.Handled)
        {
            throw new InvalidOperationException($"Debug shortcut not handled: {modifiers} + {key}");
        }
    }

    public Task ShowDebugDemoAsync(string packArchive) => RunAsync(async token =>
    {
        if (!await CloseProjectAsync(token))
        {
            return;
        }
        await services.Packs.ImportAsync(packArchive, token);
        await RefreshPacksAsync(token);
        var root = await DebugSessionService.CreateExampleAsync(services.Packs, services.DataDirectory, Path.Combine(AppContext.BaseDirectory, "device-packs"), token);
        await OpenProjectAsync(root, token);
        await services.Debugger.ToggleBreakpointAsync(F407DebugExample.RelativeFile, F407DebugExample.Call, token);
        await services.Debugger.StartOfflineAsync(token);
        await NavigateSelectedDebugFrameAsync();
        Status.Text = "F407 离线调试 · F9 断点 / F5 运行 / F10 逐过程 / F11 进入 · 未连接芯片";
    });

    public async Task RenderDebugPreviewAsync(string directory, string packArchive)
    {
        void Check(bool value, string message)
        {
            if (!value)
            {
                throw new InvalidOperationException(message);
            }
        }
        async Task Settle()
        {
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ContextIdle);
            await debugNavigationTask;
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ContextIdle);
            await debugDisassemblyTask;
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ContextIdle);
        }
        async Task WaitStopped()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (services.Debugger.State != DebugState.Stopped)
            {
                await Task.Delay(20, timeout.Token);
            }
            await Settle();
        }
        Check(RegistersTab.Visibility == Visibility.Collapsed && DebugTab.Visibility == Visibility.Collapsed, "Debug tabs should be hidden before starting");
        Check(!DebugSourceBreakpointMenu.IsEnabled && !DebugSourceSettingsMenu.IsEnabled && !DebugRunToMenu.IsEnabled, "No breakpoint commands before opening a project");
        await ShowDebugDemoAsync(packArchive);
        await Settle();
        Check(services.Debugger.State == DebugState.Stopped, "Demo start: " + Status.Text);
        Check(RegistersTab.Visibility == Visibility.Visible && DebugTab.Visibility == Visibility.Visible, "Debug tabs should appear after starting");
        Check(DebugContinueButton.IsEnabled && !DebugPauseButton.IsEnabled && !BuildButton.IsEnabled && !DownloadButton.IsEnabled, "Stopped controls");
        Check(SourceEditor.IsReadOnly && RegisterGrid.Items.Count == 56 && debugMargin!.ExecutionLine == F407DebugExample.Entry, "Editor lock, registers or execution arrow");
        var sourceTab = activeEditor!.Tab;
        var notes = AddEditor(new SourceDocument("debug-notes.md", "# Debug", System.Text.Encoding.UTF8, "", true));
        ShowDocument(notes.Tab);
        Check(!DebugSourceBreakpointMenu.IsEnabled && !DebugSourceEnableMenu.IsEnabled && !DebugSourceSettingsMenu.IsEnabled &&
            !DebugRunToMenu.IsEnabled && !debugMargin!.CanEdit && !debugMargin.CanRunToCursor, "Markdown disables source breakpoint actions");
        PressDebugShortcut(Key.F9);
        await pendingOperation;
        Check(services.Debugger.Breakpoints.Count == 1, "F9 on Markdown leaves the source breakpoint untouched");
        ShowDocument(sourceTab);
        RemoveEditor(notes);
        ShowDocument(WelcomeTab);
        Check(!DebugSourceBreakpointMenu.IsEnabled && !DebugRunToMenu.IsEnabled, "Tool page cannot act on a hidden source tab");
        ShowDocument(sourceTab);
        await Settle();
        Check(DebugSourceBreakpointMenu.IsEnabled && DebugSourceSettingsMenu.IsEnabled && DebugRunToMenu.IsEnabled &&
            debugMargin!.CanEdit && debugMargin.CanRunToCursor, "Returning to the same source restores the breakpoint menu and gutter");
        SourceEditor.TextArea.Caret.Line = F407DebugExample.Call;
        Check(DebugSourceEnableMenu.IsEnabled, "Ctrl+F9 is available on a breakpoint");
        SourceEditor.TextArea.Caret.Line = F407DebugExample.Entry;
        Check(!DebugSourceEnableMenu.IsEnabled, "Ctrl+F9 is disabled on a line without a breakpoint");
        Check(diagnosticsPausedForDebug && services.Intelligence.DiagnosticsSuspended && !diagnosticDebounce.IsEnabled, "Debug suspends live diagnostics and pending timer");
        QueueLiveDiagnostics();
        RefreshDiagnosticMarkers();
        Check(!diagnosticDebounce.IsEnabled && diagnosticRenderer!.Markers.Count == 0 && !TryShowDiagnosticHover(new Point(10, 10)), "Debug source navigation cannot restart live diagnostics or error hover");
        var requestedLine = F407DebugExample.Entry - 1;
        SourceEditor.TextArea.Caret.Line = requestedLine;
        PressDebugShortcut(Key.F9);
        await pendingOperation;
        await Settle();
        var relocated = services.Debugger.Breakpoints.Single(b => b.Line == requestedLine);
        Check(relocated.BoundLocation?.Line == F407DebugExample.Entry && debugMargin!.RelocatedRequests.Single().Line == requestedLine &&
            debugMargin.Breakpoints.Any(b => b.Id == relocated.Id && b.Line == F407DebugExample.Entry), "Relocation shows both requested and actual breakpoint positions");
        var breakpointTable = (DataGrid)DebugTools.FindName("Breakpoints");
        Check(breakpointTable.Items.Cast<BreakpointRow>().Single(b => b.Id == relocated.Id).RequestedLocation.EndsWith(":" + requestedLine, StringComparison.Ordinal), "Breakpoint table retains requested source location");
        DebugTools.ShowBreakpoints();
        UpdateLayout();
        await Settle();
        Render(this, Path.Combine(directory, "relocated-breakpoint.png"));
        await ToggleBreakpointAsync(requestedLine);
        await Settle();
        Check(debugMargin!.RelocatedRequests.Count == 0 && !services.Debugger.Breakpoints.Any(b => b.Id == relocated.Id), "Clicking requested line removes the same relocated breakpoint");
        PressDebugShortcut(Key.F5);
        await pendingOperation;
        await WaitStopped();
        Check(SourceEditor.TextArea.Caret.Line == F407DebugExample.Call && services.Debugger.Reason.Contains("命中断点", StringComparison.Ordinal), "Run to breakpoint navigation");
        PressDebugShortcut(Key.F11);
        await pendingOperation;
        await WaitStopped();
        Check(DebugOutButton.IsEnabled && services.Debugger.Snapshot.Frames.Length == 2 && SourceEditor.TextArea.Caret.Line == F407DebugExample.Function, "Step into UI");
        PressDebugShortcut(Key.F10);
        await pendingOperation;
        await WaitStopped();
        Check(services.Debugger.Snapshot.Locals.Single(v => v.Name == "doubled").Value == "2", "Locals refresh");
        DebugTools.ShowDisassembly();
        await Settle();
        var pc = uint.Parse(services.Debugger.Snapshot.Registers.Single(register => register.Name == "pc").Value.AsSpan(2), System.Globalization.NumberStyles.HexNumber);
        Check(DebugTools.DisassemblyInstructionCount > 0 && DebugTools.DisassemblyCurrentAddress == pc && DebugTools.CanReadDisassembly && DebugTools.DisassemblyStatus.Contains("离线模拟", StringComparison.Ordinal), "Disassembly must show paused PC and mark simulation");
        DebugTools.ReadDisassemblyAt("0x08000100");
        await Settle();
        Check(DebugTools.DisassemblyInstructionCount > 0 && DebugTools.DisassemblyCurrentAddress == pc, "Manual address should retain actual PC");
        DebugTools.ReadDisassemblyAt("invalid-address");
        await Settle();
        Check(DebugTools.DisassemblyInstructionCount == 0 && DebugTools.DisassemblyStatus.Contains("读取失败", StringComparison.Ordinal) && services.Debugger.State == DebugState.Stopped, "Address error must be inline without ending the session");
        DebugTools.FollowCurrentDisassembly();
        await Settle();
        foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light })
        {
            ApplyTheme(theme);
            UpdateLayout();
            await Settle();
            DebugTools.ShowDisassembly();
            await Settle();
            Render(this, Path.Combine(directory, "debug-" + theme.Id + ".png"));
            Render(DebugTools, Path.Combine(directory, "disassembly-" + theme.Id + ".png"));
            DebugTools.ShowLocals();
            UpdateLayout();
            await Settle();
            Render(DebugTools, Path.Combine(directory, "locals-" + theme.Id + ".png"));
        }
        DebugTools.ShowDisassembly();
        ApplyTheme(ThemeService.Dark);
        Width = 1100;
        Height = 720;
        UpdateLayout();
        await Settle();
        Check(BottomPanel.TranslatePoint(new Point(0, BottomPanel.ActualHeight), WindowRoot).Y <= WindowRoot.ActualHeight - 24, "Bottom debug panel clipped at minimum size");
        Check(DebugToolbar.ActualHeight > 30 && SourceEditor.ActualHeight > 120, "Editor or debug toolbar collapsed");
        Render(this, Path.Combine(directory, "debug-minimum.png"));
        var originalTypography = typographySettings;
        var originalWidth = DebugTools.Width;
        var originalAlignment = DebugTools.HorizontalAlignment;
        try
        {
            DebugTools.HorizontalAlignment = HorizontalAlignment.Left;
            DebugTools.Width = 580;
            ApplyTypography(originalTypography with
            {
                FontSize = 24
            });
            await Settle();
            var tab = DebugTools.DisassemblyTab;
            var left = tab.TranslatePoint(new Point(), DebugTools.DetailTabs).X;
            Check(tab.IsSelected && left >= -1 && left + tab.ActualWidth <= DebugTools.DetailTabs.ActualWidth + 1,
                "Changing font and width keeps the selected disassembly tab visible");
            DebugTools.Instructions.BringIntoView();
            await Settle();
            Render(DebugTools, Path.Combine(directory, "disassembly-narrow-24.png"));
            var gridHeight = DebugTools.Instructions.ActualHeight;
            var codeWidth = DebugTools.Instructions.Columns[1].ActualWidth;
            var frameWidth = DebugTools.Frames.Columns[3].ActualWidth;
            Check(gridHeight >= 99 && codeWidth >= 140 && frameWidth >= 140 && DebugTools.Instructions.Columns[2].ActualWidth >= 150,
                $"Large text retains the instruction grid and full address columns (grid {gridHeight}, code {codeWidth}, frame {frameWidth})");
            DebugTools.ShowWatches();
            await Settle();
            DebugTools.Watches.SelectedIndex = -1;
            Check(!DebugTools.RemoveWatch.IsEnabled, "Removing a watch requires a selection");
            DebugTools.Watches.SelectedIndex = 0;
            Check(DebugTools.RemoveWatch.IsEnabled && DebugTools.WatchExpression.ActualWidth >= 100 &&
                DebugTools.Watches.Columns[1].ActualWidth >= 135, "Narrow watch input, removal and value column remain usable");
            Render(DebugTools, Path.Combine(directory, "watches-narrow-24.png"));
            DebugTools.ShowBreakpoints();
            await Settle();
            breakpointTable.SelectedIndex = -1;
            Check(!DebugTools.EditBreakpoint.IsEnabled && !DebugTools.EnableBreakpoint.IsEnabled && !DebugTools.DeleteBreakpoint.IsEnabled,
                "Breakpoint actions require a selection");
            breakpointTable.SelectedIndex = 0;
            DebugTools.DeleteBreakpoint.BringIntoView();
            await Settle();
            Check(DebugTools.EditBreakpoint.IsEnabled && DebugTools.EnableBreakpoint.IsEnabled && DebugTools.DeleteBreakpoint.IsEnabled,
                "Paused breakpoint actions follow the selection");
            var firstRow = (DataGridRow)breakpointTable.ItemContainerGenerator.ContainerFromIndex(0);
            Check(firstRow.TranslatePoint(new Point(), DebugTools).Y + firstRow.ActualHeight <= DebugTools.ActualHeight + 1 &&
                DebugTools.DeleteBreakpoint.TranslatePoint(new Point(DebugTools.DeleteBreakpoint.ActualWidth, 0), DebugTools).X <= DebugTools.ActualWidth,
                "Narrow breakpoint panel keeps actions and the first row in view");
            Render(DebugTools, Path.Combine(directory, "breakpoints-narrow-24.png"));
        }
        finally
        {
            DebugTools.Width = originalWidth;
            DebugTools.HorizontalAlignment = originalAlignment;
            ApplyTypography(originalTypography);
            DebugTools.ShowDisassembly();
            await Settle();
        }
        Width = 1460;
        Height = 920;
        await services.Debugger.RefreshAsync(1);
        await Settle();
        Check(debugMargin!.SelectedLine == F407DebugExample.Call, "Selected stack frame marker");
        Check(DebugTools.DisassemblyCurrentAddress == pc, "Selecting a caller must not replace the actual PC highlight");
        PressDebugShortcut(Key.F11, ModifierKeys.Control);
        await pendingOperation;
        await WaitStopped();
        Check(services.Debugger.Snapshot.Frames.Length == 1 && !DebugOutButton.IsEnabled, "Outermost controls");
        var outerStatus = Status.Text;
        PressDebugShortcut(Key.F11, ModifierKeys.Control);
        await pendingOperation;
        Check(Status.Text == outerStatus && services.Debugger.State == DebugState.Stopped, "Outermost Ctrl+F11 must not submit an invalid action");
        SourceEditor.TextArea.Caret.Line = F407DebugExample.Call;
        PressDebugShortcut(Key.F9, ModifierKeys.Control);
        await pendingOperation;
        Check(!services.Debugger.Breakpoints.Single().Enabled, "Ctrl+F9 disables the breakpoint at the caret");
        DebugContinue_Click(this, new RoutedEventArgs());
        await pendingOperation;
        await Settle();
        Check(services.Debugger.State == DebugState.Running && Status.Text == services.Debugger.Reason && DebugStateText.Text == Status.Text,
            "Running state must reach both debug toolbar and bottom status");
        Check(!DebugSourceBreakpointMenu.IsEnabled && !DebugSourceEnableMenu.IsEnabled && !DebugSourceSettingsMenu.IsEnabled &&
            !DebugRunToMenu.IsEnabled && !debugMargin!.CanEdit && !debugMargin.CanRunToCursor, "Running disables all source breakpoint commands");
        PressDebugShortcut(Key.F5);
        PressDebugShortcut(Key.F10);
        PressDebugShortcut(Key.F11);
        PressDebugShortcut(Key.F10, ModifierKeys.Control);
        PressDebugShortcut(Key.F11, ModifierKeys.Control);
        await pendingOperation;
        Check(services.Debugger.State == DebugState.Running && Status.Text == services.Debugger.Reason, "Running ignores disabled debug shortcuts without errors");
        Check(!DebugTools.CanReadDisassembly && DebugTools.DisassemblyCurrentAddress is null && DebugTools.DisassemblyStatus.Contains("上次暂停快照", StringComparison.Ordinal), "Running disassembly must be read-disabled and visibly stale");
        Check(diagnosticsPausedForDebug && services.Intelligence.DiagnosticsSuspended, "Live diagnostics remain suspended while running");
        DebugPause_Click(this, new RoutedEventArgs());
        await pendingOperation;
        await WaitStopped();
        Check(Status.Text == services.Debugger.Reason, "Pause notification must refresh bottom status");
        Check(DebugSourceBreakpointMenu.IsEnabled && DebugRunToMenu.IsEnabled && debugMargin!.CanEdit && debugMargin.CanRunToCursor, "Pause restores breakpoint commands and run to cursor");
        Check(DebugTools.CanReadDisassembly && DebugTools.DisassemblyCurrentAddress is not null, "Pause must automatically refresh disassembly");
        DebugStop_Click(this, new RoutedEventArgs());
        await pendingOperation;
        await Settle();
        Check(!SourceEditor.IsReadOnly && BuildButton.IsEnabled && debugMargin.ExecutionLine is null && RegisterGrid.Items.Count == 0, "End debugging restores edit/build and clears snapshots");
        Check(RegistersTab.Visibility == Visibility.Collapsed && DebugTab.Visibility == Visibility.Collapsed && LeftToolTabs.SelectedIndex == 0 && BottomTabs.SelectedIndex == 0, "Debug tabs should hide after stopping");
        Check(DebugTools.DisassemblyInstructionCount == 0 && !DebugTools.CanReadDisassembly, "Stopping must clear disassembly");
        Check(!diagnosticsPausedForDebug && !services.Intelligence.DiagnosticsSuspended, "Stopping debug resumes realtime diagnostics");
        var point = services.Debugger.Breakpoints.Single();
        SourceEditor.Document.Insert(0, "// anchor test\n");
        await PersistBreakpointLinesAsync();
        await Settle();
        Check(services.Debugger.Breakpoints.Single().Line == point.Line && debugMargin.Breakpoints.Single().Line == point.Line + 1, "Unsaved edit should move visible marker without changing persisted position");
        await SaveAllSourcesAsync(RequireProject(), CancellationToken.None);
        await Settle();
        Check(services.Debugger.Breakpoints.Single().Line == point.Line + 1, "Breakpoint anchor did not follow inserted line");
        SourceEditor.Document.UndoStack.Undo();
        await SaveAllSourcesAsync(RequireProject(), CancellationToken.None);
        await Settle();
        Check(services.Debugger.Breakpoints.Single().Line == point.Line, "Breakpoint anchor did not follow undo");
        await CloseProjectAsync(CancellationToken.None);
        await Settle();
        Check(services.Debugger.Breakpoints.Count == 0 && DebugToolbar.Visibility == Visibility.Collapsed && RegisterGrid.Items.Count == 0, "Close did not clear debug UI");
        await File.WriteAllTextAsync(Path.Combine(directory, "result.txt"), "PASS: F407 offline demo; gutter binding; entry/stop navigation; run/step into/over/out; call-stack selection; register/locals UI; disassembly PC/manual address/inline error/caller selection/automatic refresh/stale running view/stop cleanup; running/paused status synchronization; busy/read-only states; restore edit/build after stop; breakpoint anchors follow edits and undo; project cleanup; dark/light/minimum-size renders. No hardware accessed.\n");
    }
}
