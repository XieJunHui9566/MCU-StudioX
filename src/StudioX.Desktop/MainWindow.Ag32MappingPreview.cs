namespace StudioX.Desktop;

using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;

public partial class MainWindow
{
    internal async Task RenderInterconnectPreviewAsync(string directory, string root)
    {
        var project = await ProjectService.ReadAsync(root);
        if (project.Logic is null)
        {
            throw new ArgumentException("需要启用 Verilog 的 AG32 工程。");
        }
        var fixture = CopyAg32PreviewProject(directory, root);
        await OpenProjectAsync(fixture, CancellationToken.None);
        await ShowAg32PinMappingPageAsync();
        var model = Ag32PinMapping.Planner.Snapshot ?? throw new InvalidOperationException(Status.Text);
        if (model.CanEdit)
        {
            var source = Ag32ConfigurationFile.Capture(project.Name, model, Ag32PinPlanValues.FromSnapshot(model));
            await RunAsync(token => ImportAg32ConfigurationAsync(fixture, source, token));
            var import = Ag32ImportTab.Content as Ag32ConfigurationPreviewView ?? throw new InvalidOperationException(Status.Text);
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                }, DispatcherPriority.ApplicationIdle);
                if (Window.GetWindow(import) != this || !import.IsVisible || !Ag32ImportTab.IsSelected ||
                    !Ag32PinMappingTab.IsVisible || !MainToolbar.IsVisible)

                {
                    throw new InvalidOperationException("配置导入预览未作为独立文档打开。");
                }
                Render(this, Path.Combine(directory, "configuration.png"));
            }
            finally
            {
                await CloseWorkspaceTabAsync(Ag32ImportTab);
            }
            if (Ag32ImportTab.Content != null || !Ag32PinMappingTab.IsSelected)

            {
                throw new InvalidOperationException("关闭导入预览后应回到引脚映射。");
            }
        }
        Ag32PinMapping.InterconnectButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await pendingOperation;
        var editor = InterconnectDocument ?? throw new InvalidOperationException(Status.Text);
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ApplicationIdle);
            if (WorkspaceTabs.SelectedItem != Ag32InterconnectTab || !Ag32PinMappingTab.IsVisible ||
                !MainCommandMenu.IsVisible || !MainToolbar.IsVisible || !WorkbenchBody.IsVisible || projectActionsBusy)

            {
                throw new InvalidOperationException("片内互联必须和源码、引脚映射共用同一文档栏。");
            }
            if (model.Interconnect is { Ips.Length: 0 })
            {
                if (!editor.Preview.IsVisible)
                {
                    editor.ShowPreview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                editor.SourceTab.IsSelected = true;
                await editor.ReferencesReady;
                await Dispatcher.InvokeAsync(() =>
                {
                }, DispatcherPriority.ApplicationIdle);
            }
            if (model.Interconnect is null || model.Interconnect.Ips.Length == 0 &&
                (editor.Wires.Children.Count == 0 || editor.References.Items.Count == 0))

            {
                throw new InvalidOperationException("未能显示已保存连线与源码。 " + editor.Message.Text);
            }
            Render(this, Path.Combine(directory, "interconnect.png"));
            if (model.Interconnect.Ips.Length != 0)
            {
                editor.IpTab.IsSelected = true;
                await Dispatcher.InvokeAsync(() =>
                {
                }, DispatcherPriority.ApplicationIdle);
                if (editor.IpTab.Content is Ag32SoftIpView draft)
                {
                    await draft.PreviewReady;
                }
                if (editor.IpTab.Content is not Ag32SoftIpView soft || soft.Rows.Children.Count != model.Interconnect.Ips.Length ||
                    soft.Verilog.Text.Length == 0 || soft.Manifest.Text.Length == 0 || soft.Header.Text.Length == 0)

                {
                    throw new InvalidOperationException("无法重开轻量 IP 设计。");
                }
                Render(this, Path.Combine(directory, "soft-ip.png"));
                soft.MakeIp.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Dispatcher.InvokeAsync(() =>
                {
                }, DispatcherPriority.ApplicationIdle);
                Render(this, Path.Combine(directory, "ip-wizard.png"));
                var wizard = soft.DetailContent.Content;
                ShowDocument(activeEditor?.Tab ?? WelcomeTab);
                await Dispatcher.InvokeAsync(() =>
                {
                }, DispatcherPriority.ApplicationIdle);
                ShowDocument(Ag32PinMappingTab);
                await ShowAg32InterconnectAsync();
                await Dispatcher.InvokeAsync(() =>
                {
                }, DispatcherPriority.ApplicationIdle);
                if (InterconnectDocument != editor || wizard is not Ag32IpWizardView || soft.DetailContent.Content != wizard || !soft.IsVisible)

                {
                    throw new InvalidOperationException("切换源码文档后制作向导丢失。");
                }
                // 只检查切换工作区的前置条件，不执行 Git 操作。
                if (await PrepareGitWorkingTreeChangeAsync(CancellationToken.None))

                {
                    throw new InvalidOperationException("不能在制作向导未关闭时替换工作区。");
                }
                ShowDocument(Ag32PinMappingTab);
                var leave = RunAsync(async token => await CloseProjectAsync(token));
                await Dispatcher.InvokeAsync(() =>
                {
                }, DispatcherPriority.ApplicationIdle);
                if (leave.IsCompleted || !editor.ExitNotice.IsVisible)

                {
                    throw new InvalidOperationException("关闭工程前应定位到片内互联草稿。");
                }
                editor.KeepEditing.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await leave;
                if (projectDirectory != fixture || !editor.Pages.IsEnabled || soft.DetailContent.Content != wizard)

                {
                    throw new InvalidOperationException("取消关闭工程后应保留原制作向导。");
                }
                editor.Back();
                soft.Versions.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Dispatcher.InvokeAsync(() =>
                {
                }, DispatcherPriority.ApplicationIdle);
                Render(this, Path.Combine(directory, "ip-versions.png"));
                editor.Back();
                if (soft.InDetail || !soft.IsVisible || Window.GetWindow(soft) != this)

                {
                    throw new InvalidOperationException("未能返回主工作区的 IP 画布。");
                }
            }
            editor.GpioTab.IsSelected = true;
            if (editor.OpenMatch.IsEnabled && editor.References.SelectedItem is Ag32SignalLocation target)
            {
                editor.OpenMatch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await pendingOperation;
                if (activeEditor?.Source.RelativePath != target.Path || InterconnectDocument != editor ||
                    SourceEditor.SelectedText != target.Code)

                {
                    throw new InvalidOperationException("跳转到源码时应保留片内互联文档。");
                }
                ShowDocument(Ag32InterconnectTab);
            }
            if (editor.HasDraft)
            {
                throw new InvalidOperationException("打开已保存的片内互联产生了意外草稿。");
            }
            await CloseWorkspaceTabAsync(Ag32InterconnectTab);
            if (InterconnectDocument != null || !Ag32PinMappingTab.IsSelected)

            {
                throw new InvalidOperationException("关闭片内互联后应返回引脚映射。");
            }
            await JsonStore.WriteAsync(Path.Combine(directory, "result.json"), new
            {
                model.DeviceId,
                model.Interconnect.Links,
                model.Interconnect.Manual,
                model.Interconnect.Ips,
                Matches = editor.References.Items.Cast<Ag32SignalLocation>(),
                Hardware = false
            });
        }
        finally
        {
            ClearAg32Documents();
            ClearEditorDocuments();
        }
    }

    private static string CopyAg32PreviewProject(string directory, string sourceProject)
    {
        var fixture = Path.Combine(directory, "fixture");
        if (Directory.Exists(fixture) || Path.GetFullPath(fixture).StartsWith(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceProject)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("请选择新的 UI 验证输出目录。");
        }
        foreach (var source in Directory.EnumerateFiles(sourceProject, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        }))
        {
            var relative = Path.GetRelativePath(sourceProject, source).Replace('\\', '/');
            if (relative.StartsWith(".build/", StringComparison.Ordinal) || relative.StartsWith(".git/", StringComparison.Ordinal) ||
                relative.StartsWith("logic/.pio/", StringComparison.Ordinal) || relative.StartsWith(".pio/", StringComparison.Ordinal))
            {
                continue;
            }
            var target = PathBoundary.Resolve(fixture, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(PathBoundary.Resolve(sourceProject, relative), target);
        }
        return fixture;
    }

    /// <summary>隔离副本验证图形转换与编辑同步；不启动 Supra 或硬件进程。</summary>
    public async Task RenderAg32MappingPreviewAsync(string directory, string sourceProject)
    {
        var sourceManifest = await ProjectService.ReadAsync(sourceProject);
        if (sourceManifest.DeviceId != "AG32VF303CCT6")
        {
            throw new ArgumentException("UI 验证需要 AG32VF303CCT6 工程。");
        }
        var originalVe = await File.ReadAllBytesAsync(PathBoundary.Resolve(sourceProject, "logic/pins.ve"));
        var fixture = CopyAg32PreviewProject(directory, sourceProject);
        await JsonStore.WriteAsync(PathBoundary.Resolve(fixture, ".studiox/project.json"), sourceManifest with
        {
            PinMapping = null,
            Logic = null
        });
        var checks = new List<string>();
        void Check(bool condition, string name)
        {
            if (!condition)
            {
                throw new InvalidOperationException(name);
            }
            checks.Add(name);
        }
        async Task LayoutAsync()
        {
            UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.Render);
        }
        await OpenProjectAsync(fixture, CancellationToken.None);
        try
        {
            Check(DownloadProbePicker.Items.Count == 2 &&
                DownloadProbePicker.Items.Cast<StudioX.Packages.DebugProbeDefinition>().Select(probe => probe.Id)
                    .SequenceEqual(new[] { "cmsis-dap", "jlink" }), "旧 AG32 工程显示 DAP 与 J-Link 两种烧录器");
            DownloadProbePicker.SelectedValue = "jlink";
            await pendingOperation;
            Check(downloadConfiguration?.Options.ProbeId == "jlink" &&
                ((StudioX.Packages.DebugProbeDefinition)DownloadProbePicker.SelectedItem).DisplayName.Contains("V9", StringComparison.Ordinal),
                "J-Link 标注 V9 及以上并保存工程选择");
            DownloadProbePicker.SelectedValue = "cmsis-dap";
            await pendingOperation;
            Ag32PinMappingRailButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pendingOperation;
            Check(Ag32PinMappingRailButton.Visibility == Visibility.Visible && Ag32PinMappingTab.IsSelected &&
                Ag32PinMapping.EnableButton.Visibility == Visibility.Visible,
                "左侧 AG32 引脚分配入口打开映射页，旧工程显示显式启用入口");
            EnableAg32PinMapping_Click(this, EventArgs.Empty);
            await pendingOperation;
            Check(currentProjectManifest?.PinMapping is not null && CodeLanguage.ForFile(activeDocument?.RelativePath ?? "") == "AGM Pin Map",
                "启用更新工程元数据并打开 VE 编辑器");
            Check(File.ReadAllBytes(PathBoundary.Resolve(fixture, "logic/pins.ve")).SequenceEqual(originalVe),
                "已有 VE 的时钟、映射和编码原字节保留");
            Check(Ag32PinMapping.EnableButton.Visibility == Visibility.Collapsed && Ag32PinMapping.OpenButton.IsEnabled &&
                Ag32PinMapping.StatusText.Text.Contains("Supra 许可", StringComparison.Ordinal),
                "启用后去掉引导并显示本机许可与凭据状态");
            // 图形保存只操作夹具；故意采用带 BOM 和 CRLF 的 VE，验证实时编辑器同步。
            ClearEditorDocuments();
            var graphicalText = "# 图形化验收原注释\r\nGPIO4_4 PIN_21 # LED\r\nHSECLK 8\r\nSYSCLK 200\r\nBUSCLK 100\r\n";
            await File.WriteAllTextAsync(PathBoundary.Resolve(fixture, "logic/pins.ve"), graphicalText, new System.Text.UTF8Encoding(true));
            await OpenSourceAsync("logic/pins.ve", CancellationToken.None);
            await ShowAg32PinMappingAsync(CancellationToken.None);
            var planner = Ag32PinMapping.Planner;
            Check(planner.Visibility == Visibility.Visible && planner.Snapshot is { CanEdit: true, Pins.Length: 48 },
                "AG32 映射页加载真实 48 脚图形与厂商功能目录");
            planner.PinTab.IsSelected = true;
            planner.UartPort.SelectedItem = "ADC / DAC / 比较器";
            Check(planner.AnalogInspector.IsVisible && planner.PackageDiagram.IsVisible, "模拟配置与封装图同屏");
            CheckBox Channel(int number) => planner.AnalogChannels.Children.OfType<CheckBox>().Single(c => Equals(c.Tag, number));
            planner.AnalogEnabled.IsChecked = true;
            Channel(0).IsChecked = true;
            Channel(4).IsChecked = true;
            planner.AnalogDac0.IsChecked = true;
            Check(planner.HasChanges && planner.GetAnalog() == new Ag32AnalogSettings(true, 17, true),
                "模拟配置控件生成 ADC 通道与 DAC 选项");
            Check(!planner.AnalogChannels.Children.OfType<CheckBox>().Any(c => Equals(c.Tag, 16)), "内部 ADC 通道不会占用封装脚");
            planner.SavePlanButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pendingOperation;
            Check(!planner.HasChanges && planner.Snapshot?.Analog == new Ag32AnalogSettings(true, 17, true) &&
                File.ReadAllText(PathBoundary.Resolve(fixture, "logic/pins.ve")).Contains("#@StudioX:ANALOG adc=0x0011 dac=1 cmp=0", StringComparison.Ordinal),
                "模拟配置通过实际保存入口写入 VE 并回读");
            Check(File.ReadAllText(PathBoundary.Resolve(fixture, Ag32SystemSupport.HeaderPath)).Contains("STUDIOX_ANALOG_ENABLED 1", StringComparison.Ordinal) &&
                planner.AnalogDac0.Tag is 14, "统一头文件启用模拟 API，页面显示当前封装固定引脚");
            await LayoutAsync();
            Width = 1380;
            Height = 1080;
            planner.BringIntoView();
            await LayoutAsync();
            Render(this, Path.Combine(directory, "analog-configuration.png"));
            await ExerciseAg32TimingControlsAsync(directory, fixture, planner, Check, LayoutAsync);
            planner.PinTab.IsSelected = true;
            await LayoutAsync();
            planner.PackageDiagram.Children.OfType<Button>().Single(button => Equals(button.Tag, 10))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await LayoutAsync();
            Check(planner.ActivePinMenu is null && planner.AnalogInspector.IsVisible,
                $"预留的模拟引脚不能再被菜单分配为数字功能（{planner.PinDetails.Text}，当前页 {planner.UartPort.SelectedItem}）");
            planner.AnalogEnabled.IsChecked = false;
            planner.SavePlanButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pendingOperation;
            Check(!planner.HasChanges && !planner.Snapshot!.Analog!.Enabled &&
                !File.ReadAllText(PathBoundary.Resolve(fixture, "logic/pins.ve")).Contains("#@StudioX:ANALOG", StringComparison.Ordinal),
                "关闭模拟配置移除标记并释放引脚");
            await LayoutAsync();
            Ag32PinFunctionMenu OpenPinMenu(int number)
            {
                planner.PackageDiagram.Children.OfType<Button>().Single(button => Equals(button.Tag, number))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return planner.ActivePinMenu ?? throw new InvalidOperationException("点击引脚没有打开功能菜单。");
            }
            static MenuItem FunctionItem(Ag32PinFunctionMenu menu, string name)
            {
                menu.SearchBox.Text = name;
                menu.UpdateLayout();
                var function = menu.Items.OfType<Ag32PinFunction>().Single(item => item.Name == name);
                return (MenuItem)menu.ItemContainerGenerator.ContainerFromItem(function);
            }
            async Task ChooseAsync(MenuItem item)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                }, DispatcherPriority.ApplicationIdle);
                // Invoke 经过 WPF 的关闭、延迟 Click 流程；直接 RaiseEvent 会遗漏该顺序。
                ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)).Invoke();
                await Dispatcher.InvokeAsync(() =>
                {
                }, DispatcherPriority.ApplicationIdle);
            }

            var pinMenu = OpenPinMenu(2);
            Check(pinMenu.IsOpen && !planner.HasChanges && planner.GetAssignments().Single().PinNumber == 21,
                "左键点击打开引脚菜单，未选功能时不改变分配");
            pinMenu.IsOpen = false;
            // WPF 在弹出层完成关闭后发出 Closed，等待输入队列清理引用。
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ApplicationIdle);
            for (var attempt = 0; attempt < 20 && planner.ActivePinMenu is not null; attempt++)
            {
                await Task.Delay(50);
            }
            Check(planner.ActivePinMenu is null && !planner.HasChanges, "关闭菜单不创建脏草稿");
            pinMenu = OpenPinMenu(2);
            pinMenu.SearchBox.Text = "gpio4_4";
            Check(pinMenu.Items.OfType<Ag32PinFunction>().Select(item => item.Name).SequenceEqual(new[] { "GPIO4_4" }),
                "搜索不区分大小写，仅显示匹配功能");
            var gpioItem = FunctionItem(pinMenu, "GPIO4_4");
            Check(((StackPanel)gpioItem.Header).Children.OfType<TextBlock>().First().Text == "GPIO4_4" &&
                ((StackPanel)gpioItem.Header).Children.OfType<TextBlock>().Last().Text.Contains("PIN_21", StringComparison.Ordinal),
                "菜单保留功能下划线并提示占用的引脚");
            await ChooseAsync(gpioItem);
            Check(!pinMenu.IsOpen && planner.ActivePinMenu is null, "选择功能后立即关闭菜单");
            Check(planner.HasChanges && planner.GetAssignments().Length == 2 &&
                planner.AssignmentsGrid.SelectedItem is Ag32PinAssignment { PinNumber: 2 },
                "同一功能分配到新引脚时保留原分配供冲突修正");
            Check(!planner.SavePlanButton.IsEnabled && planner.ConflictStatus.Visibility == Visibility.Visible &&
                planner.ConflictStatus.Text.Contains("PIN_21", StringComparison.Ordinal) &&
                planner.ConflictStatus.Text.Contains("PIN_2", StringComparison.Ordinal),
                "冲突列出两个物理引脚并禁止保存");
            foreach (var number in new[] { 2, 21 })
            {
                var button = planner.PackageDiagram.Children.OfType<Button>().Single(button => Equals(button.Tag, number));
                var caption = planner.PackageDiagram.Children.OfType<TextBlock>().Single(label => Equals(label.Tag, number));
                Check(button.Background.ToString() == FindResource("ErrorColor").ToString() &&
                    caption.Text == "GPIO4_4", $"PIN_{number} 标红并在引脚外侧显示功能名");
            }
            await LayoutAsync();
            Render(planner.PackageDiagram, Path.Combine(directory, "pin-conflict.png"));
            Check((await services.Files.ReadAsync(fixture, "logic/pins.ve")).Text.Contains("PIN_21", StringComparison.Ordinal),
                "未保存图形草稿不会改写 VE");
            await RefreshAg32PinMappingStatusAsync(CancellationToken.None);
            Check(planner.HasChanges && planner.GetAssignments().Length == 2,
                "后台状态刷新保留图形草稿");
            await ChooseAsync(OpenPinMenu(21).ResetItem);
            Check(planner.SavePlanButton.IsEnabled && planner.ConflictStatus.Visibility == Visibility.Collapsed &&
                planner.GetAssignments().Single().PinNumber == 2, "移除旧分配后消除冲突并恢复保存");
            planner.AssignmentsGrid.SelectedItem = planner.GetAssignments().Single();
            planner.PinName.Text = "LED1";
            planner.PinDirection.SelectedValue = "OUTPUT";
            planner.PinPull.SelectedValue = "UP";
            planner.PinOutputType.SelectedValue = "OPEN_DRAIN";
            Check(planner.GetAssignments().Single() is { Pull: "UP", OutputType: "OPEN_DRAIN" } && planner.HasChanges,
                "上拉与开漏进入同一图形草稿");
            planner.PinDirection.SelectedValue = "INPUT";
            Check(!planner.PinOutputType.IsEnabled && planner.PinPull.IsEnabled &&
                planner.GetAssignments().Single() is { Pull: "UP", OutputType: "PUSH_PULL" }, "输入保留上拉且不启用开漏输出");
            planner.PinDirection.SelectedValue = "OUTPUT";
            planner.PinOutputType.SelectedValue = "OPEN_DRAIN";
            planner.SetBusy(true);
            Check(!planner.PinPull.IsEnabled && !planner.PinOutputType.IsEnabled, "构建忙碌时禁用电气属性编辑");
            planner.SetBusy(false);
            Check(planner.GetAssignments().Single() is { Name: "LED1", Direction: "OUTPUT" } && planner.SavePlanButton.IsEnabled,
                "引脚名称及 GPIO 输出方向进入同一图形草稿");
            planner.SavePlanButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pendingOperation;
            Check(!planner.HasChanges && planner.Snapshot!.Assignments.Single().PinNumber == 2 &&
                activeEditor!.Buffer.Text.Contains("GPIO4_4 PIN_2", StringComparison.Ordinal) && !activeEditor.IsDirty,
                "图形保存生成实际约束并立即同步已打开的 VE 编辑器");
            Check(activeEditor!.Buffer.Text.Contains("GPIO4_4 PIN_2:OUTPUT #LED1", StringComparison.Ordinal) &&
                (await services.Files.ReadAsync(fixture, Ag32SystemSupport.HeaderPath)).Text.Contains("#define LED1_Port GPIO4", StringComparison.Ordinal) &&
                (await services.Files.ReadAsync(fixture, Ag32SystemSupport.SourcePath)).IsReadOnly,
                "VE 命名注释和受管系统头文件 / 实现同步生成");
            planner.AssignmentsGrid.SelectedItem = planner.GetAssignments().Single();
            Check(planner.PinPull.SelectedValue as string == "UP" && planner.PinOutputType.SelectedValue as string == "OPEN_DRAIN" &&
                (await services.Ag32PinPlanning.ReadAsync(fixture)).Assignments.Single() is { Pull: "UP", OutputType: "OPEN_DRAIN" },
                "电气设置保存后重新选择及从磁盘读取均恢复");
            await LayoutAsync();
            planner.PinOutputType.BringIntoView();
            await LayoutAsync();
            Render(this, Path.Combine(directory, "named-pin-system.png"));
            var electricalBounds = planner.PinOutputType.TransformToAncestor(Ag32PinMapping)
                .TransformBounds(new Rect(planner.PinOutputType.RenderSize));
            Check(electricalBounds.Top >= 0 && electricalBounds.Bottom <= Ag32PinMapping.ActualHeight,
                "GPIO 电气选项可滚动到当前可见区域，控件完整显示");
            Check(planner.SdcButton.IsEnabled && planner.VexButton.IsEnabled &&
                planner.ConstraintDetails.Text.Contains("studiox-clocks.sdc", StringComparison.Ordinal),
                "保存后可查看厂商引脚约束与时钟 SDC");
            Check((await File.ReadAllBytesAsync(PathBoundary.Resolve(fixture, "logic/pins.ve"))) is [0xef, 0xbb, 0xbf, ..] &&
                activeEditor!.Buffer.Text.Contains("# 图形化验收原注释", StringComparison.Ordinal),
                "图形保存保留 BOM、中文原注释");
            planner.SdcButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pendingOperation;
            Check(activeDocument?.RelativePath.EndsWith("studiox-clocks.sdc", StringComparison.Ordinal) == true &&
                activeEditor!.Buffer.Text.Contains("create_clock", StringComparison.Ordinal),
                "约束按钮打开实际生成的 SDC 文档");
            ShowDocument(Ag32PinMappingTab);
            await LayoutAsync();
            await ChooseAsync(FunctionItem(OpenPinMenu(21), "GPIO4_4"));
            Check(HasUnsavedAiProjectChanges(), "图形草稿进入 Agent 未保存修改保护");
            await ChooseAsync(OpenPinMenu(2).ResetItem);
            await SaveAllSourcesAsync(fixture, CancellationToken.None);
            Check(!planner.HasChanges && planner.Snapshot!.Assignments.Single().PinNumber == 21,
                "保存全部先提交图形草稿，普通编译不会遗漏映射修改");
            var originalSnapshot = planner.Snapshot!;
            await ChooseAsync(FunctionItem(OpenPinMenu(21), "GPIO4_4"));
            Check(!planner.HasChanges, "重复选择当前功能不产生脏草稿");
            var replacement = originalSnapshot.Functions.First(function => function.Name.StartsWith("GPIO", StringComparison.Ordinal) && function.Name != "GPIO4_4");
            await ChooseAsync(FunctionItem(OpenPinMenu(21), replacement.Name));
            Check(planner.GetAssignments() is [{ PinNumber: 21 } replaced] && replaced.Function == replacement.Name,
                "菜单选择其它功能仅替换当前物理引脚");
            planner.SetSnapshot(originalSnapshot);
            var reservedMenu = OpenPinMenu(originalSnapshot.Pins.First(pin => !pin.CanAssign).Number);
            Check(!reservedMenu.Items.OfType<Ag32PinFunction>().Any() && !planner.HasChanges,
                "保留引脚仅显示说明，不提供可分配功能");
            var staleMenu = OpenPinMenu(2);
            var staleItem = FunctionItem(staleMenu, "GPIO4_4");
            planner.SetBusy(true);
            staleItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(!staleMenu.IsOpen && planner.ActivePinMenu is null && !planner.HasChanges,
                "进入忙碌状态关闭菜单并拒绝旧菜单选择");
            planner.SetBusy(false);
            staleMenu = OpenPinMenu(2);
            staleItem = FunctionItem(staleMenu, "GPIO4_4");
            planner.SetSnapshot(originalSnapshot);
            staleItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(!staleMenu.IsOpen && !planner.HasChanges && planner.GetAssignments().Single().PinNumber == 21,
                "重载引脚数据使旧菜单失效");
            // 模拟编辑器基于旧 VE 打开，后台读取期间用户开始输入。新读数不得恢复旧表单。
            planner.SetSnapshot(originalSnapshot with
            {
                SourceSha256 = new string('0', 64)
            });
            var refreshing = RefreshAg32PinPlanAsync(fixture, CancellationToken.None);
            planner.SysClock.Text = "120";
            await refreshing;
            Check(planner.HasChanges && planner.SysClock.Text == "120", "读取期间创建的新草稿不会被旧请求覆盖");
            planner.SetSnapshot(originalSnapshot with
            {
                CanEdit = false
            });
            var readOnlyMenu = OpenPinMenu(2);
            Check(!readOnlyMenu.Items.OfType<Ag32PinFunction>().Any() && !planner.HasChanges,
                "只读 VE 的引脚菜单不提供分配功能");
            planner.SetSnapshot(originalSnapshot);
            await RefreshPacksAsync(CancellationToken.None);
            ShowDocument(Ag32PinMappingTab);
            foreach (var profile in Ag32DeviceCatalog.All)
            {
                // 只创建读目录所需的小夹具；封装与固定脚来自真实包和锁定转换器。
                var pack = installedPacks.Single(item => item.Manifest.Devices.Any(device => device.Id == profile.DeviceId));
                var device = pack.Manifest.Devices.Single(item => item.Id == profile.DeviceId);
                var modelRoot = Path.Combine(directory, "diagram-models", profile.DeviceId);
                var modelProject = ProjectService.Plan(pack, profile.DeviceId, device.Templates.First().Id, "diagram_fixture").Project;
                await JsonStore.WriteAsync(PathBoundary.Resolve(modelRoot, ".studiox/project.json"), modelProject);
                await JsonStore.WriteAsync(PathBoundary.Resolve(modelRoot, "device/manifest.json"), pack.Manifest);
                Directory.CreateDirectory(Path.Combine(modelRoot, "logic"));
                await File.WriteAllTextAsync(Path.Combine(modelRoot, "logic/pins.ve"), "GPIO4_4 PIN_2\n");
                var modelSnapshot = await services.Ag32PinPlanning.ReadAsync(modelRoot);
                // 独立图形不参加当前工程的激活刷新，避免截图时被 CCT6 页面的状态回填。
                var modelDiagram = new Ag32PackageDiagram();
                modelDiagram.SetPackage(profile.DeviceId, profile.PackageName);
                modelDiagram.SetPins(modelSnapshot.Pins.Select(pin => new Ag32PackagePinVisual(pin.Number,
                    pin.CanAssign, pin.Number == 2 ? "GPIO4_4" : null)).ToArray(), 2);
                modelDiagram.Measure(new Size(modelDiagram.Width, modelDiagram.Height));
                modelDiagram.Arrange(new Rect(0, 0, modelDiagram.Width, modelDiagram.Height));
                modelDiagram.UpdateLayout();
                Check(modelDiagram.Children.OfType<Button>().Count() == profile.PinCount,
                    "四边封装图完整呈现 " + profile.DeviceId + " / " + profile.PackageName);
                Render(modelDiagram, Path.Combine(directory, "package-" + profile.DeviceId + ".png"));
            }
            planner.SetSnapshot(originalSnapshot);
            planner.AssignmentsGrid.SelectedItem = planner.GetAssignments().Single();
            var initialDiagramZoom = planner.DiagramZoom.Value;
            planner.DiagramZoom.Value = planner.DiagramZoom.Maximum;
            await LayoutAsync();
            var diagramViewport = planner.DiagramViewport;
            Check(diagramViewport.ScrollableHeight > 0 && diagramViewport.ScrollableWidth > 0,
                "高脚数封装可放大并在两轴滚动查看");
            planner.DiagramZoom.Value = initialDiagramZoom;
            if (BottomPanel.Visibility == Visibility.Visible)
            {
                ToggleBottom_Click(this, new RoutedEventArgs());
            }
            // 将图形区滚动到可视区域，截图检查完整封装与操作表格。
            planner.PinTab.IsSelected = true;
            await LayoutAsync();
            Render(this, Path.Combine(directory, "graphical-pin-planning.png"));
            ClearEditorDocuments();
            await File.WriteAllBytesAsync(PathBoundary.Resolve(fixture, "logic/pins.ve"), originalVe);
            await OpenSourceAsync("logic/pins.ve", CancellationToken.None);
            await ShowAg32PinMappingAsync(CancellationToken.None);
            var veEditor = activeEditor ?? throw new InvalidOperationException("缺少 VE 文档。");
            var disk = await services.Files.ReadAsync(fixture, "logic/pins.ve");
            await File.WriteAllTextAsync(PathBoundary.Resolve(fixture, "logic/pins.ve"), disk.Text + "# MCP 外部写入验证\n");
            await SyncAiEditorAfterWriteAsync(fixture, aiProjectGeneration, "logic/pins.ve", false);
            Check(veEditor.Buffer.Text.Contains("MCP 外部写入验证", StringComparison.Ordinal) && !veEditor.IsDirty,
                "已保存 VE 的工具写入实时同步编辑区");
            veEditor.Buffer.Insert(0, "# 用户未保存内容\n");
            await File.WriteAllTextAsync(PathBoundary.Resolve(fixture, "logic/pins.ve"), disk.Text + "# 第二份磁盘内容\n");
            await SyncAiEditorAfterWriteAsync(fixture, aiProjectGeneration, "logic/pins.ve", false);
            Check(veEditor.IsDirty && veEditor.Buffer.Text.Contains("用户未保存内容", StringComparison.Ordinal) &&
                !veEditor.Buffer.Text.Contains("第二份磁盘内容", StringComparison.Ordinal), "VE 脏缓冲区保留，不被工具写入覆盖");
            // 脏缓冲区验证已经完成；只在夹具丢弃两份测试修改，不能绕过正常保存的磁盘哈希检查。
            ClearEditorDocuments();
            await File.WriteAllTextAsync(PathBoundary.Resolve(fixture, "logic/pins.ve"), disk.Text);
            await OpenSourceAsync("logic/pins.ve", CancellationToken.None);
            File.Delete(PathBoundary.Resolve(fixture, "logic/pins.ve"));
            await ShowAg32PinMappingAsync(CancellationToken.None);
            Check(Ag32PinMapping.EnableButton.Visibility == Visibility.Visible &&
                Ag32PinMapping.EnableButton.Content is string repairText && repairText == "恢复 .ve 模板",
                "已启用工程的缺失 VE 显示显式恢复入口");
            EnableAg32PinMapping_Click(this, EventArgs.Empty);
            await pendingOperation;
            Check(File.Exists(PathBoundary.Resolve(fixture, "logic/pins.ve")) && activeEditor?.Buffer.Text ==
                File.ReadAllText(PathBoundary.Resolve(fixture, "logic/pins.ve")),
                "恢复模板同步已打开的干净 VE 缓冲区");
            ClearEditorDocuments();
            await File.WriteAllTextAsync(PathBoundary.Resolve(fixture, "logic/pins.ve"), disk.Text);
            await OpenSourceAsync("logic/pins.ve", CancellationToken.None);
            await ShowAg32PinMappingAsync(CancellationToken.None);
            Width = 1380;
            Height = 980;
            foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light })
            {
                ApplyTheme(theme);
                await LayoutAsync();
                Render(this, Path.Combine(directory, "mapping-" + theme.Id + ".png"));
                var themedMenu = OpenPinMenu(2);
                await LayoutAsync();
                themedMenu.UpdateLayout();
                Check(themedMenu.IsVisible && themedMenu.ActualHeight <= 460 && themedMenu.ActualWidth >= 285,
                    "引脚菜单限制高度并可滚动 " + theme.Id);
                Render(themedMenu, Path.Combine(directory, "pin-menu-" + theme.Id + ".png"));
                themedMenu.SearchBox.Text = "GPIO4_4";
                await LayoutAsync();
                themedMenu.UpdateLayout();
                Render(themedMenu, Path.Combine(directory, "pin-menu-filtered-" + theme.Id + ".png"));
                themedMenu.IsOpen = false;
            }
            await CloseProjectAsync(CancellationToken.None);
            Check(Ag32PinMappingTab.Visibility == Visibility.Collapsed && Ag32PinMappingRailButton.Visibility == Visibility.Collapsed,
                "关闭工程清理映射入口");
            Check(File.ReadAllBytes(PathBoundary.Resolve(sourceProject, "logic/pins.ve")).SequenceEqual(originalVe), "源工程 VE 不变");
            await File.WriteAllTextAsync(Path.Combine(directory, "result.json"), JsonSerializer.Serialize(new
            {
                success = true,
                checks,
                hardwareConnected = false,
                vendorConverterExecuted = true,
                supraExecuted = false,
                sourceVeSha256 = Convert.ToHexString(SHA256.HashData(originalVe))
            }, JsonStore.Options));
        }
        finally
        {
            // 失败夹具也丢弃测试缓冲区，自动退出不进入用户文件保存对话框。
            ClearEditorDocuments();
        }
    }
}
