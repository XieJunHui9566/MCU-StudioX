namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Engine;

public partial class MainWindow
{
    /// <summary>仅传入导入验证工具生成的隔离工程；不接触原项目和硬件。</summary>
    public async Task RenderCubeMxPreviewAsync(string directory, string fixture)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var plan = await new ProjectDirectoryInspector(services.CubeMx).InspectForDialogAsync(fixture, review: true);
        var inspection = plan.CubeMx ?? throw new InvalidOperationException("Missing CubeMX inspection.");
        var identified = clock.ElapsedMilliseconds;
        var previous = await ProjectService.ReadAsync(fixture);
        foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light })
        {
            ApplyTheme(theme);
            var refreshing = theme.Id == ThemeService.Light.Id;
            var dialog = new CubeMxImportWindow(inspection, refreshing ? previous : null) { Owner = this, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -18000 };
            dialog.Show();
            dialog.UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.Render);
            if (inspection.PresetsPending)
            {
                if (dialog.ApplyButton.IsEnabled || dialog.Configuration.IsEnabled)

                {
                    throw new InvalidOperationException("Pending preset confirmation enabled.");
                }
                var displayed = clock.ElapsedMilliseconds;
                Render(dialog, Path.Combine(directory, "pending-" + theme.Id + ".png"));
                var ready = await dialog.LoadPresetsAsync(inspection, refreshing ? previous : null, services.CubeMx, CancellationToken.None);
                if (!dialog.ApplyButton.IsEnabled || !dialog.Configuration.IsEnabled || ready.PresetsPending)

                {
                    throw new InvalidOperationException("CMake presets did not become available.");
                }
                if (!refreshing)
                {
                    await File.WriteAllTextAsync(Path.Combine(directory, "presets.txt"),
                                        $"identified={identified}ms displayed={displayed}ms loaded={clock.ElapsedMilliseconds}ms");
                }
            }
            if (dialog.ConfigurePreset != (refreshing ? previous.CubeMx!.ConfigurePreset : "Debug") ||
                refreshing && !dialog.Title.Contains("更新", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Import did not select the actual Debug preset.");
            }
            Render(dialog, Path.Combine(directory, "import-" + theme.Id + ".png"));
            dialog.Close();
        }
        ApplyTheme(ThemeService.Dark);
        ShowDocument(WelcomeTab);
        UpdateLayout();
        await Dispatcher.InvokeAsync(() =>
        {
        }, DispatcherPriority.Render);
        Render(this, Path.Combine(directory, "welcome.png"));
        if (OpenConfigurationButton.Visibility != Visibility.Collapsed)

        {
            throw new InvalidOperationException("CubeMX button visible without a project.");
        }
        await OpenFromCommandLineAsync(fixture);
        if (activeDocument?.RelativePath != "Core/Src/main.c" || !services.Intelligence.IsReady || !BuildButton.IsEnabled || !DownloadButton.IsEnabled || (await FindProjectNodeAsync("Core/Src"))?.IsExpanded != true)
        {
            throw new InvalidOperationException("Imported project did not open correctly: " + Status.Text);
        }
        if (!OpenConfigurationButton.IsVisible || !OpenConfigurationButton.IsEnabled ||
            OpenConfigurationButton.ToolTip is not string tip || !tip.Contains(inspection.IocFile, StringComparison.Ordinal))

        {
            throw new InvalidOperationException("CubeMX launch button is missing or bound to the wrong file.");
        }
        UpdateProjectActions(true);
        if (OpenConfigurationButton.IsEnabled)
        {
            throw new InvalidOperationException("CubeMX launch enabled while busy.");
        }
        UpdateProjectActions(false);
        // 只切换隔离工程的下拉框，不点击调试或下载。
        var savedProbe = (string)DownloadProbePicker.SelectedValue;
        foreach (var probe in new[] { "jlink", "cmsis-dap", "stlink", savedProbe })
        {
            DownloadProbePicker.SelectedValue = probe;
            await pendingOperation;
            var supported = probe != "jlink";
            if (downloadConfiguration?.Options.ProbeId != probe || !DownloadButton.IsEnabled ||
                DebugStartButton.IsEnabled != supported || DebugStartMenu.IsEnabled != supported ||
                !supported && (DebugStartButton.ToolTip as string)?.Contains("ST-Link", StringComparison.Ordinal) != true)
            {
                throw new InvalidOperationException("CubeMX debug/download availability failed for " + probe + ": " + Status.Text);
            }
        }
        await OpenSourceAsync("CMakeLists.txt", CancellationToken.None);
        if (SourceEditor.IsReadOnly)
        {
            throw new InvalidOperationException("User CMake became read-only.");
        }
        var cmake = SourceEditor.Text + "\ntarget_sources(" + inspection.Name[..Math.Min(3, inspection.Name.Length)];
        var hints = await services.CMake.GetAsync(fixture, "CMakeLists.txt", cmake, cmake.Length);
        if (!hints.Suggestions.Any(suggestion => suggestion.Label == inspection.Name))
        {
            throw new InvalidOperationException("CubeMX CMake target completion missing.");
        }
        await OpenSourceAsync("Core/Src/main.c", CancellationToken.None);
        Build_Click(this, new RoutedEventArgs());
        await pendingOperation;
        if (Status.Text != "编译成功，退出代码：0" || !BuildLog.Text.TrimEnd().EndsWith(Status.Text, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Imported desktop build failed: " + BuildLog.Text);
        }
        // 构建期间积压的文件通知在命令结束后处理。先等本批同步完成，再模拟下一次跳转。
        await projectSyncTask;
        var position = SourceEditor.Text.IndexOf("HAL_Init();", StringComparison.Ordinal) + 3;
        QueueCodeNavigation(true, position);
        await navigationTask;
        if (activeDocument?.RelativePath.EndsWith("hal.h", StringComparison.OrdinalIgnoreCase) != true)
        {
            throw new InvalidOperationException($"Imported editor declaration jump failed: {Status.Text} / {activeDocument?.RelativePath} / ready={NavigationReady} / canNavigate={CanNavigateCode}");
        }
        await TravelNavigationAsync(backwards: true);
        SourceEditor.ScrollToLine(65);
        UpdateLayout();
        await Dispatcher.InvokeAsync(() =>
        {
        }, DispatcherPriority.Render);
        Render(this, Path.Combine(directory, "workspace.png"));
        ApplyTheme(ThemeService.Light);
        ApplyTypography(typographySettings with
        {
            FontSize = 24
        });
        Width = MinWidth;
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
        Render(this, Path.Combine(directory, "cubemx-toolbar-minimum.png"));
        if (!OpenConfigurationButton.IsVisible || !OpenConfigurationButton.IsEnabled ||
            CancelButton.TranslatePoint(new Point(), MainToolbar).Y > 10)

        {
            throw new InvalidOperationException("CubeMX toolbar overflow.");
        }
        await CloseProjectAsync(CancellationToken.None);
        if (ProjectTree.Items.Count != 0 || services.Intelligence.IsReady || OpenConfigurationButton.Visibility != Visibility.Collapsed)
        {
            throw new InvalidOperationException("Import workspace did not close.");
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "result.txt"), "PASS: deferred preset confirmation, import dialog in both themes, welcome entry, CubeMX toolbar target, busy/close and large-font layout, imported Core/Src tree and main tab, CMake editing/target completion, desktop build summary, declaration jump/back, close cleanup.\n");
    }
}
