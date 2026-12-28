namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

public partial class MainWindow
{
    /// <summary>在隔离用户目录验证真实控件与弹窗；不打开工程、连接硬件或测试 MCP 服务。</summary>
    public async Task RenderUiStylePreviewAsync(string directory, string? dialogName = null)
    {
        var checks = new List<string>();
        void Check(bool value, string label)
        {
            if (!value)
            {
                throw new InvalidOperationException(label);
            }
            checks.Add(label);
        }
        Check(ProjectToolsMenu.Items.OfType<MenuItem>().All(item => !item.Header.ToString()!.Contains("LVGL", StringComparison.Ordinal)) &&
            workbenchCommands.All(command => !command.Title.Contains("延时与波特率", StringComparison.Ordinal)),
            "retired LVGL and STC timing actions are absent from menus and commands");
        Check(sourceContextMenu is null || sourceContextMenu.Items.OfType<MenuItem>()
                .All(item => !item.Header.ToString()!.Contains("延时与波特率", StringComparison.Ordinal)),
            "retired STC timing action is absent from the source context menu");
        Check(WorkspaceTabs.Items.OfType<TabItem>().All(item => !Equals(item.Header, "LVGL PC 预览")),
            "retired LVGL preview document is absent");
        var originalTypography = typographySettings;
        var originalFont = System.Windows.Application.Current.Resources["WorkbenchFontFamily"];
        var originalSize = System.Windows.Application.Current.Resources["WorkbenchFontSize"];
        var custom = ThemeService.Dark with
        {
            Id = "studiox.style-audit",
            DisplayName = "Style audit",
            Colors = new(ThemeService.Dark.Colors)
            {
                ["Accent"] = "#B8E986",
                ["OnAccent"] = "#163020"
            }
        };
        var connectionAttempts = new List<(bool Reset, bool Hla, CancellationToken Token)>();
        var cases = new (string Name, Func<Control> Create)[]
        {
            ("controls", CreateGallery),
            ("f103-stlink", () => new DebugConnectionWindow(services.DebugLaunch, "STM32F103C8T6 · ST-Link · SWD 1000 kHz", true,
                (reset, hla, token) =>
                {
                    connectionAttempts.Add((reset, hla, token));
                    throw new InvalidOperationException("离线连接测试，未访问探针");
                }, allowStLinkHla: true)),
            ("ag32-interconnect", CreateInterconnectPreview),
            ("ag32-ip-wizard", () => new Ag32IpWizardView()),
            ("ag32-ip-review", () => new Ag32IpReviewView(Ag32PinPlanningService.HandshakeExample()[1].Package!,
                "检查参数和端口。导入不会自动执行自检。", "加入草稿")),
            ("ag32-soft-ip", () => new Ag32SoftIpView(InterconnectSample(), [],
                _ => throw new InvalidOperationException("No writes in preview"), example: true)),
            ("ag32-motion", () => new Ag32SoftIpView(InterconnectSample(), [],
                _ => throw new InvalidOperationException("No writes in preview"))),
            ("ag32-serial", () => new Ag32SoftIpView(InterconnectSample(), [],
                _ => throw new InvalidOperationException("No writes in preview"))),
            ("ag32-shared", () => new Ag32SoftIpView(InterconnectSample(5), [],
                _ => throw new InvalidOperationException("No writes in preview"))),
            ("ag32-signal", () => new Ag32SoftIpView(InterconnectSample(5), [],
                _ => throw new InvalidOperationException("No writes in preview"))),
            ("ag32-interlock", () => new Ag32SoftIpView(InterconnectSample(5), [],
                _ => throw new InvalidOperationException("No writes in preview"))),
            ("ag32-multi", () => new Ag32SoftIpView(InterconnectSample(3), [],
                _ => throw new InvalidOperationException("No writes in preview"))),
            ("ag32-open", () => new Ag32SoftIpView(InterconnectSample(), [],
                _ => throw new InvalidOperationException("No writes in preview"))),
            ("ag32-onewire", () => new Ag32SoftIpView(InterconnectSample(), [],
                _ => throw new InvalidOperationException("No writes in preview"))),
            ("pic-memory", () => new PicMemoryWriteWindow("0x20")),
            ("pic-programmers", () => new PicDownloadWindow(new(), [new("AUDIT-A"), new("AUDIT-B")], () => throw new InvalidOperationException("UI audit must not enumerate USB"))),
            ("symbol-rename", () => new SymbolRenameDialog("sensor_temperature")),
            ("file-name", () => new EntryNameWindow("文件名称", "请输入新的文件名称，修改后可继续在工程中编辑。", "main.c", false)),
            ("ai-mcp", () => new AiMcpServerWindow(services.AiMcp))
        };
        if (dialogName is not null)
        {
            cases = [cases.Single(item => item.Name == dialogName)];
        }
        try
        {
            var editorBefore = editorSettings;
            var codeSize = SourceEditor.FontSize;
            Check(ToolInventory.Text.Length == 0 && !TextFontCatalog.ListingStarted, "welcome does not scan toolsets or enumerate system fonts");
            ShowDocument(ExtensionsTab);
            await Settle();
            await inventoryTask;
            Check(ToolInventory.Text.Length > 0 && inventoryRead is null, "plugin page requests metadata only on display");
            ShowDocument(WelcomeTab);
            ExtensionsTab.Visibility = Visibility.Collapsed;
            var stripe = BitmapSource.Create(4, 4096, 96, 96, PixelFormats.Gray8, null, new byte[16384], 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(stripe));
            var source = Path.Combine(directory, "narrow.png");
            using (var stream = File.Create(source))
            {
                encoder.Save(stream);
            }
            var asset = await services.Appearance.ImportAsync(source, BackgroundKind.Image);
            var wall = new BackgroundSettings(Kind: BackgroundKind.Image, Asset: asset);
            var thumbnail = await LoadWallpaperAsync(services.Appearance, wall, CancellationToken.None);
            Check(thumbnail.IsFrozen && thumbnail.PixelWidth is 2 or 3 && thumbnail.PixelHeight == 2560,
                "extreme aspect ratio decodes on worker with bounded dimensions");
            ApplyBackground(wall, thumbnail);
            var surface = FindResource("EditorSurface");
            ApplyBackground(wall with
            {
                Opacity = .52,
                Dim = .1
            });
            Check(ReferenceEquals(BackgroundImage.Source, thumbnail) && ReferenceEquals(FindResource("EditorSurface"), surface),
                "sliders reuse decoded wallpaper and shared surface brushes");
            ApplyBackground(new());
            InterfaceLarger.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            InterfaceLarger.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            InterfaceSmaller.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await pendingZoomSave;
            Check(FontSize == originalTypography.FontSize + 1 && (await services.Typography.LoadAsync()).FontSize == FontSize,
                "view menu persists the last interface size after consecutive clicks");
            InterfaceDefault.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await pendingZoomSave;
            Check(FontSize == TypographySettings.DefaultSize && !InterfaceDefault.IsEnabled,
                "reset restores only the default interface size");

            var dark = ThemeService.Dark;
            ApplyTheme(dark);
            var family = TextFontCatalog.IsTextFamily("Cambria Math") ? "Cambria Math" : "Segoe UI";
            ApplyTypography(originalTypography with
            {
                FontFamily = family,
                FontSize = 16
            });
            var outputMenu = BuildLog.ContextMenu!;
            outputMenu.PlacementTarget = BuildLog;
            outputMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            outputMenu.IsOpen = true;
            try
            {
                await Settle();
                var copy = outputMenu.Items.OfType<MenuItem>().First(item => Equals(item.Header, "复制"));
                Save(outputMenu, "output-context-menu-16.png");
                Check(copy.FontFamily.Source == family + ", Microsoft YaHei UI" && copy.FontSize == 16 &&
                    typographySettings.FontFamily == family && editorSettings == editorBefore,
                    $"output Copy uses Chinese fallback and preserves font settings ({copy.FontFamily.Source}, {copy.FontSize})");
            }
            finally
            {
                outputMenu.IsOpen = false;
            }
            foreach (var theme in new[] { dark, ThemeService.Light, custom })
            {
                ApplyTheme(theme);
                ApplyTypography(originalTypography);
                var settings = new AppearanceWindow(services, CurrentStyle, backgroundSettings, PreviewAppearance)
                {
                    Owner = this,
                    ShowActivated = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000
                };
                settings.Show();
                try
                {
                    settings.InterfaceSize.Value = TypographySettings.MaximumSize;
                    await Settle();
                    Check(FontSize == 24 && settings.FontSize == 24 && WorkspaceViewMenu.FontSize == 24 &&
                        Status.FontSize == 22 && BuildButton.FontSize == 24 && !InterfaceLarger.IsEnabled,
                        theme.Id + " large interface font reaches menu, toolbars, status and open settings");
                    Check(editorSettings == editorBefore && SourceEditor.FontSize == codeSize,
                        theme.Id + " changing interface size preserves source editor settings");
                    Check(ReferenceEquals(currentTheme, theme), theme.Id + " resizing text retains the active theme instance");
                    Check(settings.SaveButton.ActualHeight > 30 && settings.SaveButton.TransformToAncestor(settings)
                        .TransformBounds(new Rect(settings.SaveButton.RenderSize)).Bottom <= settings.ActualHeight,
                        theme.Id + " save action remains accessible at maximum font size");
                    Save(settings, theme.Id + "-appearance-24.png");
                    Save(this, theme.Id + "-workbench-24.png");
                    settings.ReviewCopies.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await settings.StorageTask;
                    await Settle();
                    Check(settings.RemoveCopies.IsVisible && settings.KeepCopies.IsVisible && settings.ReviewCopies.IsVisible &&
                        settings.RemoveCopies.TransformToAncestor(settings).TransformBounds(new Rect(settings.RemoveCopies.RenderSize)).Bottom <=
                            settings.SaveButton.TransformToAncestor(settings).Transform(new Point()).Y &&
                        File.Exists(services.Appearance.Resolve(wall)),
                        theme.Id + " cleanup previews size with explicit keep or remove actions");
                    Save(settings, theme.Id + "-storage-24.png");
                    settings.KeepCopies.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(!settings.RemoveCopies.IsVisible && File.Exists(services.Appearance.Resolve(wall)), "keep leaves original copy intact");
                    if (theme == custom)
                    {
                        settings.ReviewCopies.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await settings.StorageTask;
                        settings.RemoveCopies.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await settings.StorageTask;
                        Check(settings.StorageSummary.Text.StartsWith("已删除 1 个", StringComparison.Ordinal) && File.Exists(source),
                            "explicit cleanup removes only the unused copy and keeps the imported source");
                    }
                    if (theme.Id == dark.Id)
                    {
                        var originalWidth = Width;
                        var originalHeight = Height;
                        Width = MinWidth;
                        Height = MinHeight;
                        await Settle();
                        var stopBounds = CancelButton.TransformToAncestor(MainToolbar).TransformBounds(new Rect(CancelButton.RenderSize));
                        Check(ActualWidth == MinWidth && ActualHeight == MinHeight && CancelButton.IsVisible &&
                            stopBounds.Right <= MainToolbar.ActualWidth && stopBounds.Bottom <= MainToolbar.ActualHeight,
                            "toolbar wraps inside the minimum window at maximum interface size");
                        Check(WelcomeActions.Children.OfType<Button>().All(button =>
                            button.TransformToAncestor(WelcomeActions).TransformBounds(new Rect(button.RenderSize)).Right <= WelcomeActions.ActualWidth),
                            "welcome actions fit the minimum window at maximum interface size");
                        Save(this, "workbench-narrow-24.png");
                        Width = originalWidth;
                        Height = originalHeight;
                        await Settle();
                        Check(await settings.CommitAsync() && (await services.Typography.LoadAsync()).FontSize == 24,
                            "apply persists large interface font through typography service");
                        settings.InterfaceSize.Value = TypographySettings.MinimumSize;
                        await Settle();
                        Check(FontSize == 11 && !InterfaceSmaller.IsEnabled, "minimum size disables further reductions");
                    }
                }
                finally
                {
                    settings.Close();
                }
                Check(FontSize == (theme.Id == dark.Id ? 24 : originalTypography.FontSize),
                    theme.Id + " cancel restores the last applied interface size");
                ApplyTypography(originalTypography);
                await services.Typography.SaveAsync(originalTypography);
                var selectedTab = WorkspaceTabs.SelectedItem;
                var packagesVisibility = PackagesTab.Visibility;
                PackagesTab.Visibility = Visibility.Visible;
                WorkspaceTabs.SelectedItem = PackagesTab;
                ProjectName.Text = "四梯开发板";
                System.Windows.Application.Current.Resources["WorkbenchFontSize"] = 18d;
                await Settle();
                ProjectName.BringIntoView();
                await Settle();
                Save(this, theme.Id + "-chinese-project-name.png");
                var fixture = new DeviceDefinition("GD32E230C8", "GD32E230C8", "arm", 0x08000000, 65536, 0x20000000, 8192,
                    "arm.gnu", "1.0.0", "arm-gnu-15.2.rel1", ["-mcpu=cortex-m23", "-mthumb"], [], [], [], "", [], [], []);
                ShowDeviceDownloadHint("gigadevice.gd32e23x", fixture, null);
                Check(SelectedDeviceCapability.Text.Contains("CMSIS-DAP", StringComparison.Ordinal) &&
                    SelectedDeviceCapability.Text.Contains("暂无在线调试", StringComparison.Ordinal), theme.Id + " DAP download only");
                SelectedDeviceCapability.BringIntoView();
                await Settle();
                Save(this, theme.Id + "-dap.png");
                ShowDeviceDownloadHint("unknown", fixture with
                {
                    Id = "示例型号"
                }, null);
                Check(SelectedDeviceCapability.Text.Contains("暂无下载配置", StringComparison.Ordinal), theme.Id + " unsupported device hint");
                await Settle();
                Save(this, theme.Id + "-no-dap.png");
                RefreshDeviceDownloadHint();
                WorkspaceTabs.SelectedItem = selectedTab;
                PackagesTab.Visibility = packagesVisibility;
                Check(ColorOf(WelcomeCreateIcon.Foreground) == theme.Colors["OnAccent"] &&
                    ColorOf(WelcomeCreateLabel.Foreground) == theme.Colors["OnAccent"] &&
                    ColorOf(GitHubAvatarInitial.Foreground) == theme.Colors["OnAccent"] &&
                    ColorOf(AiSendButton.Foreground) == theme.Colors["OnAccent"], theme.Id + " workbench controls follow OnAccent");
                ShowBottom(0);
                BottomRow.Height = new GridLength(300);
                BuildLog.Clear();
                BeginBuildOutput("MX251 构建进度演示");
                ReportBuildToolLine("[MX251] 编译源文件 [1/2] src/OLED.c");
                Check(buildOutputMeasurement?.Percent == 50 && buildOutputPhase == "MX251 · 编译源文件", "MX251 uses actual source counts");
                await Settle();
                Save(this, theme.Id + "-mx251-progress.png");
                ReportBuildToolLine("[MX251] 编译源文件 [2/2] src/OLED.c");
                Check(buildOutputActive, "source count completion is not build success");
                ReportBuildToolLine("[MX251] 链接固件");
                Check(buildOutputMeasurement is null && buildOutputPhase == "MX251 · 链接固件", "link stage clears previous percentage");
                System.Windows.Application.Current.Resources["WorkbenchFontSize"] = 18d;
                await Settle();
                Save(this, theme.Id + "-mx251-link-large.png");
                FinishBuildOutput("进度演示结束", null);
                BottomRow.Height = new GridLength(150);
                foreach (var (name, create) in cases)
                {
                    System.Windows.Application.Current.Resources["WorkbenchFontFamily"] = new FontFamily("Microsoft YaHei UI");
                    System.Windows.Application.Current.Resources["WorkbenchFontSize"] = 13d;
                    var dialog = create();
                    try
                    {
                        if (dialog is Window popup)
                        {
                            popup.Owner = this;
                            popup.ShowInTaskbar = false;
                            popup.ShowActivated = false;
                            popup.Show();
                        }
                        else if (dialog is Ag32InterconnectView document)
                        {
                            ShowInterconnectDocument(document);
                        }
                        else
                        {
                            Ag32InterconnectTab.Content = dialog;
                            ShowDocument(Ag32InterconnectTab);
                        }
                        await Settle();
                        Check(dialog.FontSize == 13 && dialog.FontFamily.Source == "Microsoft YaHei UI" && dialog.UseLayoutRounding,
                            theme.Id + "/" + name + " inherits shared typography and layout rounding");
                        if (dialog is Ag32InterconnectView bridge)
                        {
                            bridge.Bits.SelectedIndex = 3;
                            bridge.PortName.Text = "payload";
                            bridge.WidthPicker.SelectedIndex = 3;
                            bridge.NewPortButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                            Check(bridge.Links.Length == 3 && bridge.Wires.Children.Count > 0 && bridge.BitValues.Children.Count == 4 &&
                                bridge.CCode.Text.Contains("FPGA_payload_Write") && bridge.Verilog.Text.Contains("[3:0] payload"),
                                theme.Id + " interconnect edits the draft and previews both interfaces");
                            Check(bridge.Links.Last().RegisterWrite && bridge.Verilog.Text.Contains("posedge sys_gck"),
                                theme.Id + " new writes preview SYSCLK sampling");
                            bridge.ClockMode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(!bridge.Links.Last().RegisterWrite && !bridge.Verilog.Text.Contains("posedge sys_gck"),
                                theme.Id + " direct wire remains selectable");
                            bridge.UndoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            var sample = (Button)bridge.BitValues.Children[0];
                            sample.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(bridge.Example.Text.Contains("FPGA_payload_Write(8)") && bridge.Example.Text.Contains("0x40") &&
                                bridge.Links.Last().Initial == 0, theme.Id + " bit preview does not edit the startup value");
                            bridge.UndoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(bridge.Links.Length == 2 && !bridge.ApplyButton.IsEnabled && bridge.RedoButton.IsEnabled,
                                theme.Id + " undo restores the original wiring");
                            bridge.RedoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            bridge.Search.Text = "GPIO4_6";
                            Check(bridge.Ports.Items.Count == 1 && bridge.Bits.SelectedIndex == 3 &&
                                bridge.BitValues.Children.Count == 4, theme.Id + " search resolves each bus bit after redo");
                            bridge.Search.Clear();
                            await Settle();
                            await CheckInlineNavigation(bridge, theme.Id);
                        }
                        if (dialog is Ag32SoftIpView motion && name == "ag32-motion")
                        {
                            motion.MotionExample.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                            Check(motion.Apply.IsEnabled && motion.Rows.Children.Count == 3 && motion.Wires.Children.Count == 1 &&
                                motion.Header.Text.Contains("SX_axis_Delta") && motion.Header.Text.Contains("SX_drive_Set") &&
                                motion.Verilog.Text.Contains(".brake(sx_ip_axis_error0)") && motion.Manifest.Text.Contains("ip_axis_b3"),
                                theme.Id + " four encoder channels routed to PWM brake");
                            motion.Mode.SelectedIndex = 0;
                            Check(motion.Verilog.Text.Contains(".CENTER(0)") && motion.Header.Text.Contains("SX_drive_PERIOD_TICKS 5000u"),
                                theme.Id + " edge alignment and period");
                            motion.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            motion.AddPwm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(motion.Apply.IsEnabled && motion.Choice.SelectedIndex == 1 && motion.Verilog.Text.Contains(".WORDS(2)"),
                                theme.Id + " second PWM reserves a separate register");
                            Check(motion.Verilog.Text.Contains(".SHARED(1)") && motion.Manifest.Text.Contains("Shared PWM counter") &&
                                motion.Manifest.Text.Contains("+0x04"), theme.Id + " PWM timer and address map");
                            motion.Choice.SelectedIndex = 0;
                            Check(!motion.Apply.IsEnabled, theme.Id + " PWM word conflict");
                            motion.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            motion.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(motion.InstanceName.Text == "drive" && motion.Apply.IsEnabled, theme.Id + " motion undo restores PWM selection");
                            motion.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            motion.AddEncoder.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            motion.InputPicker.SelectedIndex = 0;
                            Check(motion.Apply.IsEnabled && motion.Header.Text.Contains("SX_axis1_Drive") && motion.Verilog.Text.Contains("wire [1:0] ip_axis1_ab1"),
                                theme.Id + " paired GPIO encoder inputs");
                            motion.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            motion.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            motion.MotionExample.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                        }
                        else if (dialog is Ag32SoftIpView serial && name == "ag32-serial")
                        {
                            serial.SerialExample.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                            Check(serial.Apply.IsEnabled && serial.Rows.Children.Count == 4 && serial.Wires.Children.Count == 1 &&
                                serial.Verilog.Text.Contains(".ACTIVE(8)") && serial.Header.Text.Contains("SX_line_TryWrite") &&
                                serial.Header.Text.Contains("SX_bus_TryStart"), theme.Id + " serial pair and completion event");
                            serial.ActivePhase.Text = "2";
                            Check(!serial.Apply.IsEnabled, theme.Id + " reject short SPI pulse");
                            serial.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            serial.Choice.SelectedIndex = 0;
                            Check(!serial.Apply.IsEnabled, theme.Id + " block serial word conflict");
                            serial.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            serial.AddEdge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(serial.Apply.IsEnabled && serial.Verilog.Text.Split(".din(sx_ip_bus_done)").Length == 3,
                                theme.Id + " serial completion is the default event source");
                            serial.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            serial.AddUart.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            serial.Baud.SelectedItem = 9600;
                            Check(serial.Apply.IsEnabled && serial.Choice.SelectedIndex == 2 && serial.Verilog.Text.Contains(".TICKS(20833)"),
                                theme.Id + " baud at 200 MHz and next available word");
                            serial.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            serial.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                        }
                        else if (dialog is Ag32SoftIpView wire && name == "ag32-onewire")
                        {
                            wire.OneWireExample.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                            Check(wire.Apply.IsEnabled && wire.Rows.Children.Count == 3 && wire.Wires.Children.Count == 1 &&
                                !wire.Routing.IsVisible && wire.Header.Text.Contains("SX_sensor_PollTemperature") &&
                                wire.Verilog.Text.Contains("inout wire ip_sensor_dq") && wire.Verilog.Text.Contains(".MHZ(200)"),
                                theme.Id + " one-wire sample on one DQ pin");
                            wire.Mode.SelectedIndex = 0;
                            Check(wire.Verilog.Text.Contains(".SAMPLE(12)"), theme.Id + " sample timing");
                            wire.AddOneWire.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(wire.Choice.SelectedIndex == 1 && wire.Manifest.Text.Contains("ip_sensor1_dq"),
                                theme.Id + " second single-wire bus");
                            wire.Choice.SelectedIndex = 0;
                            Check(!wire.Apply.IsEnabled, theme.Id + " dedicated word conflict");
                            for (var i = 0; i < 3; i++)
                            {
                                wire.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            Check(wire.Apply.IsEnabled && wire.Verilog.Text.Contains(".SAMPLE(14)"), theme.Id + " undo bus edits");
                            Check(wire.WireFields.IsVisible && wire.Header.Text.Contains("SX_sensor_StartScan") &&
                                !wire.Verilog.Text.Contains("ip_sensor_spu"), theme.Id + " search without SPU");
                            wire.StrongPullup.IsChecked = true;
                            wire.StrongPullup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(wire.Apply.IsEnabled && wire.Verilog.Text.Contains("output wire ip_sensor_spu") &&
                                wire.Header.Text.Contains("SX_sensor_HAS_SPU 1"), theme.Id + " hardware pull-up switch");
                            wire.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(wire.StrongPullup.IsChecked == false && !wire.Verilog.Text.Contains("ip_sensor_spu"),
                                theme.Id + " undo SPU");
                            wire.Redo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                        }
                        else if (dialog is Ag32IpWizardView wizard)
                        {
                            wizard.Key.Text = "bad/id";
                            Check(!wizard.Create.IsEnabled, "reject invalid IP id");
                            wizard.Key.Text = "my_io";
                            wizard.Basis.SelectedIndex = 1;
                            Check(wizard.Package != null && wizard.Create.IsEnabled, "open template controls");
                            wizard.Basis.SelectedIndex = 0;
                            Check(wizard.Package?.Layout?.Registers.Length == 4 && wizard.Summary.Text.Contains("sample1"),
                                "register generator preview");
                        }
                        else if (dialog is Ag32SoftIpView interlock && name == "ag32-interlock")
                        {
                            interlock.Interlock.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                            Check(interlock.Graph.VerticalOffset > 0 || interlock.Graph.ScrollableHeight == 0,
                                theme.Id + " focus on the interlock after loading the example");
                            Check(interlock.Apply.IsEnabled && interlock.Manifest.Text.Contains("ip_route_selects_pad3") &&
                                interlock.Verilog.Text.Contains(".inhibit(sx_ip_guard_fault)") &&
                                interlock.Header.Text.Contains("SX_bus_TryStart"), "interlock, SPI and split chip selects");
                        }
                        else if (dialog is Ag32SoftIpView signal && name == "ag32-signal")
                        {
                            signal.Handshake.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(signal.Apply.IsEnabled && signal.Header.Text.Contains("LOCAL_INT0") &&
                                signal.Verilog.Text.Contains(".request(sx_ip_request_out)"), "CDC wiring and sticky IRQ");
                            signal.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            var file = Ag32PinPlanningService.ListSoftIpLibrary().Single(path =>
                                System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) == "mux4");
                            signal.AddPackage(await Ag32PinPlanningService.ImportSoftIpAsync(file));
                            await Settle();
                            // 高 DPI 下 WPF 对齐布局后可能保留不足一个物理像素的偏移。
                            var scrollPixels = signal.Graph.VerticalOffset * VisualTreeHelper.GetDpi(signal.Graph).DpiScaleY;
                            Check(signal.Apply.IsEnabled && signal.AddBank.IsEnabled &&
                                signal.Header.Text.Contains("SX_mux4_1_Drive_sel") && !signal.Header.Text.Contains("SX_mux4_1_BASE") &&
                                scrollPixels < 1 &&
                                !Descendants(signal.MultiFields).OfType<TextBox>().Any(t => t.Name == "WindowOffset"),
                                theme.Id + $" signal-only import leaves AHB free (scroll={scrollPixels}px)");
                        }
                        else if (dialog is Ag32SoftIpView shared && name == "ag32-shared")
                        {
                            var package = Ag32PinPlanningService.PeakExample()[0].Package!;
                            shared.AddPackage(package);
                            shared.AddPackage(package);
                            Check(shared.Apply.IsEnabled && shared.Rows.Children.Count == 3 &&
                                shared.Header.Text.Contains("SX_peak_monitor2_WORD_hits 5u"), theme.Id + " share bank");
                            var shift = Descendants(shared.MultiFields).OfType<TextBox>().Single(t => t.Name == "WindowOffset");
                            shift.Text = "0x300";
                            Descendants(shared.MultiFields).OfType<Button>().Single(b => Equals(b.Content, "锁定"))
                                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(shared.Apply.IsEnabled && shared.Header.Text.Contains("SX_peak_monitor2_OFFSET_hits 0x308u"),
                                theme.Id + " automatic allocation and manual relocation");
                            shared.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(shared.Header.Text.Contains("SX_regs1_WORDS 6u"), theme.Id + " undo relocation");
                            shared.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            shared.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            shared.SharedExample.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(shared.Apply.IsEnabled && shared.Header.Text.Contains("SX_right_OFFSET_hits 0x208u") &&
                                shared.Mode.Items.Count == 16, theme.Id + " shared example");
                            shared.Mode.SelectedIndex = 15;
                            void ToggleMemory(bool logicOnly)
                            {
                                var choice = Descendants(shared.MapRows).OfType<CheckBox>().Single(c => c.Name == "LogicOnly");
                                choice.IsChecked = logicOnly;
                                choice.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            Check(shared.Manifest.Text.Contains("1 块 M9K") && shared.Manifest.Text.Contains("BUSCLK") &&
                                shared.Verilog.Text.Contains(".store_clk(bus_clock)"), theme.Id + " automatic M9K readback");
                            ToggleMemory(true);
                            Check(shared.Apply.IsEnabled && !shared.Verilog.Text.Contains("alta_ram9k") &&
                                shared.Header.Text.Contains("SX_right_OFFSET_hits 0x208u"), theme.Id + " logic only");
                            shared.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(shared.Verilog.Text.Contains("alta_ram9k"), theme.Id + " restore M9K");
                            Descendants(shared.MapRows).OfType<TextBox>().Single(p => p.Name == "Offset15").Text = "0x10";
                            Check(!shared.Apply.IsEnabled, theme.Id + " high slot status collision");
                            shared.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            shared.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(shared.Apply.IsEnabled && shared.Header.Text.Contains("SX_regs_WORDS 8u"), theme.Id + " restore example");
                            var samplePackage = Ag32PinPlanningService.ListSoftIpLibrary().Single(file =>
                                System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(file)) == "pulse_train");
                            shared.AddPackage(await Ag32PinPlanningService.ImportSoftIpAsync(samplePackage));
                            await Settle();
                            var address = Descendants(shared.MultiFields).OfType<TextBox>().Single(t => t.Name == "WindowOffset");
                            address.Text = "0x500";
                            Descendants(shared.MultiFields).OfType<Button>().Single(b => Equals(b.Content, "锁定"))
                                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(shared.Apply.IsEnabled && shared.RegisterView.Text.Contains("BASE=0x60010500") &&
                                shared.Header.Text.Contains("0x60010500u") && shared.BudgetText.Text.Contains("LUT"),
                                theme.Id + " package window, C driver, register reference and budget");
                            shared.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            shared.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                        }
                        else if (dialog is Ag32SoftIpView multi && name == "ag32-multi")
                        {
                            T ControlByName<T>(string id) where T : FrameworkElement =>
                                Descendants(multi.MultiFields).OfType<T>().Single(e => e.Name == id);
                            multi.AddPackage(Ag32PinPlanningService.PeakExample()[0].Package!);
                            Check(multi.Apply.IsEnabled && multi.Rows.Children.Count == 2 &&
                                multi.Header.Text.Contains("SX_peak_monitor1_Write_limit") &&
                                multi.Header.Text.Contains("SX_peak_monitor1_Read_hits"), theme.Id + " auto-bind WO/RW/RO");
                            multi.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            multi.PeakExample.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                            Check(multi.Apply.IsEnabled && multi.Wires.Children.Count == 4 &&
                                multi.Header.Text.Contains("SX_meter_WORD_mask 3u"), theme.Id + " multi-port wiring");
                            ControlByName<TextBox>("Value_WIDTH").Text = "8";
                            ControlByName<TextBox>("Value_BITS").Text = "16";
                            Check(multi.Apply.IsEnabled && multi.Verilog.Text.Contains(".WIDTH(8), .BITS(16)") &&
                                multi.Header.Text.Contains("SX_meter_WIDTH_hits 16u"), theme.Id + " independent parameters");
                            ControlByName<ComboBox>("Input_b").SelectedIndex = 0;
                            Check(multi.Verilog.Text.Contains(".b(8'b0)") && multi.Verilog.Text.Contains(".a(sx_ip_regs_words[0+:8])"),
                                theme.Id + " change one input");
                            ControlByName<TextBox>("WindowOffset").Text = "0x20";
                            Descendants(multi.MultiFields).OfType<Button>().Single(b => Equals(b.Content, "锁定"))
                                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(multi.Message.Text.Contains("冲突") && multi.Header.Text.Contains("SX_meter_OFFSET_hits 0x108u"),
                                theme.Id + " window collision leaves map unchanged");
                            for (var i = 0; i < 3; i++)
                            {
                                multi.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            multi.InstanceName.Text = "newmeter";
                            Check(multi.Apply.IsEnabled && multi.Verilog.Text.Contains(".din(sx_ip_newmeter_alarm)"),
                                theme.Id + " multi-port rename");
                            multi.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                        }
                        else if (dialog is Ag32SoftIpView bank && name == "ag32-open")
                        {
                            bank.AddPackage(Ag32PinPlanningService.CounterExample()[0].Package!);
                            Check(bank.Apply.IsEnabled && bank.Rows.Children.Count == 2 && Descendants(bank.MultiFields).OfType<TextBox>().Single(t => t.Name == "Value_VALUE").Text == "8" &&
                                bank.Header.Text.Contains("SX_pulse_counter1_WriteWord"), theme.Id + " imported module auto-allocates word");
                            Descendants(bank.MultiFields).OfType<TextBox>().Single(t => t.Name == "Value_VALUE").Text = "17";
                            Check(!bank.Apply.IsEnabled, theme.Id + " imported parameter limits");
                            bank.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            bank.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            bank.OpenExample.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                            Check(bank.Apply.IsEnabled && bank.CustomMap.IsChecked == true &&
                                bank.Header.Text.Contains("SX_regs_IRQn LOCAL_INT2_IRQn") &&
                                bank.Verilog.Text.Contains("sx_open_pulse_counter"), theme.Id + " open IP example");
                            T Field<T>(string id) where T : FrameworkElement =>
                                Descendants(bank.MapRows).OfType<T>().Single(e => e.Name == id);
                            Field<TextBox>("Offset0").Text = "0x44";
                            Check(!bank.Apply.IsEnabled && bank.Header.Text == "", theme.Id + " duplicate offset");
                            Field<TextBox>("Offset0").Text = "100";
                            Field<ComboBox>("Access0").SelectedIndex = 1;
                            Check(bank.Apply.IsEnabled && bank.Header.Text.Contains("WORD0_OFFSET 0x64u /* RO */"),
                                theme.Id + " independent address and permission");
                            Field<TextBox>("InterruptMask").Text = "1";
                            Check(!bank.Apply.IsEnabled, theme.Id + " unconnected interrupt source");
                            bank.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            var source31 = Field<CheckBox>("Source31");
                            source31.IsChecked = false;
                            source31.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(!bank.Apply.IsEnabled && Field<TextBox>("InterruptMask").Text == "0x00000000",
                                theme.Id + " interrupt source checkbox clears high bit");
                            source31.IsChecked = true;
                            source31.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(bank.Apply.IsEnabled && Field<TextBox>("InterruptMask").Text == "0x80000000",
                                theme.Id + " interrupt source checkbox selects high bit");
                            Field<ComboBox>("InterruptLine").SelectedIndex = 0;
                            Check(bank.Apply.IsEnabled && !bank.Header.Text.Contains("SX_regs_IRQn"), theme.Id + " interrupt off");
                            bank.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(bank.Apply.IsEnabled && bank.Header.Text.Contains("SX_regs_IRQn"), theme.Id + " undo interrupt");
                            for (var i = 0; i < 5; i++)
                            {
                                bank.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            Check(bank.Apply.IsEnabled && bank.Header.Text.Contains("WORD0_OFFSET 0x3C0u /* RW */"),
                                theme.Id + " restore example layout");
                            await Settle();
                        }
                        else if (dialog is Ag32SoftIpView soft)
                        {
                            Check(soft.Apply.IsEnabled && soft.Rows.Children.Count == 4 && soft.Wires.Children.Count == 2 && soft.Header.Text.Contains("SX_event1_Clear") &&
                                soft.Verilog.Text.Contains(".SAMPLES(1000000)") && soft.Manifest.Text.Contains("GPIO4_0"),
                                theme.Id + " soft IP chain, generated interfaces and manifest");
                            Check(soft.PackageTools.IsVisible && soft.RunSelfTest.IsEnabled &&
                                soft.PackageInfo.Text.Contains("debounce") && soft.PackageInfo.Text.Contains("LUT") && soft.BudgetText.Text.Contains("LUT"),
                                theme.Id + " built-in format 3 test and resource estimate");
                            var builtIn = Ag32PinPlanningService.ListSoftIpLibrary().Single(file =>
                                System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(file)) == "spi");
                            soft.AddPackage(await Ag32PinPlanningService.ImportSoftIpAsync(builtIn));
                            Check(soft.Apply.IsEnabled && soft.PackageInfo.Text.Contains("spi") && soft.RunSelfTest.IsEnabled &&
                                soft.Header.Text.Contains("SX_bus1_TryStart") && soft.RegisterView.Text.Contains("keep[28:28]"),
                                theme.Id + " format 3 dedicated import with mapped driver and self-test");
                            soft.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            soft.Samples.Text = "0";
                            Check(!soft.Apply.IsEnabled && soft.Header.Text.Length == 0, theme.Id + " invalid sample count blocks generation");
                            soft.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(soft.Apply.IsEnabled && soft.Samples.Text == "1000000", theme.Id + " soft IP undo");
                            soft.InstanceName.Text = "button_filter";
                            Check(soft.Verilog.Text.Contains(".din(sx_ip_button_filter_out)") && soft.Header.Text.Contains("SX_button_filter_Read"),
                                theme.Id + " soft IP rename follows references");
                            soft.OutputPicker.SelectedIndex = soft.OutputPicker.Items.Count - 1;
                            Check(soft.Header.Text.Contains("SX_button_filter_MASK (1u << 31)"), theme.Id + " soft IP status bit selection");
                            soft.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            soft.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                        }
                        var primary = dialog switch
                        {
                            Ag32InterconnectView links => links.ApplyButton,
                            Ag32SoftIpView design => design.Apply,
                            Ag32IpReviewView review => review.Accept,
                            Ag32IpWizardView creator => creator.Create,
                            _ => Descendants(dialog).OfType<Button>().Single(b => b.IsDefault)
                        };
                        Check(ColorOf(primary.Background) == theme.Colors["Accent"] && ColorOf(primary.Foreground) == theme.Colors["OnAccent"],
                            theme.Id + "/" + name + " default action follows Accent / OnAccent");
                        Save(dialog, theme.Id + "-" + name + ".png");
                        System.Windows.Application.Current.Resources["WorkbenchFontSize"] = 18d;
                        System.Windows.Application.Current.Resources["WorkbenchFontFamily"] = new FontFamily("Segoe UI, Microsoft YaHei UI");
                        await Settle();
                        Check(dialog.FontSize == 18 && primary.FontSize == 18 && dialog.FontFamily.Source == "Segoe UI, Microsoft YaHei UI",
                            theme.Id + "/" + name + " already-open window follows font changes");
                        var bounds = primary.TransformToAncestor(dialog).TransformBounds(new Rect(primary.RenderSize));
                        Check(bounds.Top >= 0 && bounds.Bottom <= dialog.ActualHeight && bounds.Left >= 0 && bounds.Right <= dialog.ActualWidth,
                            theme.Id + "/" + name + " primary action remains inside enlarged dialog");
                        var clipped = Descendants(dialog).OfType<TextBlock>().Where(t => t.IsVisible && t.Text.Length > 0 && t.TextWrapping == TextWrapping.NoWrap &&
                            t.TextTrimming == TextTrimming.None && t.ActualWidth > 0 && t.DesiredSize.Width > t.ActualWidth + 1).Select(t => t.Text).ToArray();
                        Check(clipped.Length == 0, theme.Id + "/" + name + " visible labels are not clipped: " + string.Join(" / ", clipped));
                        Save(dialog, theme.Id + "-" + name + "-large.png");
                        if (dialog is DebugConnectionWindow)
                        {
                            var options = Descendants(dialog).OfType<CheckBox>().Where(b => b.IsVisible).ToArray();
                            Check(options.Length == 2 && options.All(b => b.IsChecked == false),
                                theme.Id + " ST-Link starts without HLA or reset");
                            var before = connectionAttempts.Count;
                            primary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                            Check(primary.IsEnabled && options.All(b => b.IsEnabled) && connectionAttempts.Count == before + 1,
                                theme.Id + " failure allows explicit retry without reconnecting by itself");
                            options.Single(b => b.Content?.ToString()?.Contains("HLA") == true).IsChecked = true;
                            primary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Settle();
                            Check(connectionAttempts.Count == before + 2 && connectionAttempts[^2] is { Reset: false, Hla: false } &&
                                connectionAttempts[^1] is { Reset: false, Hla: true } &&
                                connectionAttempts[^1].Token != connectionAttempts[^2].Token,
                                theme.Id + " ST-Link retry applies HLA independently of reset with a new token");
                        }
                        if (name == "controls")
                        {
                            var password = Descendants(dialog).OfType<PasswordBox>().Single();
                            Check(ColorOf(password.Background) == theme.Colors["Background"] && ColorOf(password.Foreground) == theme.Colors["Text"],
                                theme.Id + " password field follows shared input colors");
                            var bubble = Descendants(dialog).OfType<Grid>().Single(g => Equals(g.Tag, "user-bubble"));
                            Check(Descendants(bubble).OfType<TextBlock>().All(t => ColorOf(t.Foreground) == theme.Colors["OnAccent"]),
                                theme.Id + " AI user text follows OnAccent");
                        }
                    }
                    finally
                    {
                        if (dialog is Window popup)
                        {
                            popup.Close();
                        }
                        else
                        {
                            CloseAg32Tab(Ag32InterconnectTab);
                        }
                    }
                }
            }
            await JsonStore.WriteAsync(Path.Combine(directory, "result.json"), new
            {
                passed = true,
                hardware = false,
                paidApi = false,
                themes = 3,
                dialogs = cases.Length,
                screenshots = System.IO.Directory.EnumerateFiles(directory, "*.png").Count(),
                checks
            });
        }
        finally
        {
            ApplyTypography(originalTypography);
            System.Windows.Application.Current.Resources["WorkbenchFontFamily"] = originalFont;
            System.Windows.Application.Current.Resources["WorkbenchFontSize"] = originalSize;
            ApplyTheme(ThemeService.Dark);
        }

        Ag32InterconnectView CreateInterconnectPreview() => new(InterconnectSample(),
            (_, _) => throw new InvalidOperationException("No writes in preview"))
        {
            IpLibrary = services.Ag32PinPlanning.IpLibrary,
            SelfTest = (_, _) => Task.FromResult(new StudioX.Engine.Hdl.HdlWaveform(1, 100, []))
        };

        async Task CheckInlineNavigation(Ag32InterconnectView bridge, string theme)
        {
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var windows = System.Windows.Application.Current.Windows.Count;
            bridge.IpTab.IsSelected = true;
            await Settle();
            var ip = (Ag32SoftIpView)bridge.IpTab.Content;
            Check(Window.GetWindow(ip) == this && ip.Manifest.Text.Contains("payload") && WorkbenchBody.IsVisible &&
                MainToolbar.IsVisible && MainCommandMenu.IsVisible && Ag32InterconnectTab.IsSelected &&
                Ag32InterconnectTab.Content == bridge && WorkspaceTabs.IsVisible && !projectActionsBusy,
                theme + " IP editor shares the document strip and current GPIO draft");
            Click(ip.ShowPalette);
            Click(ip.AddBank);
            Check(ip.Apply.IsEnabled && ip.HasChanges && !ip.Palette.IsVisible, theme + " compact module picker adds to the draft");
            System.Windows.Input.ApplicationCommands.Help.Execute(null, ip.IpGuide);
            await Settle();
            Check(helpTab?.IsSelected == true && helpCenter?.SelectedArticle?.Id == "ag32-soft-ip" &&
                System.Windows.Application.Current.Windows.Count == windows, theme + " IP help opens in the document strip");
            await CloseWorkspaceTabAsync(helpTab!);
            ShowDocument(Ag32InterconnectTab);
            await Settle();
            Check(ip.IsVisible && ip.HasChanges && ip.Undo.IsEnabled, theme + " help preserves IP draft and undo history");
            Click(ip.MakeIp);
            Check(ip.DetailContent.Content is Ag32IpWizardView && !bridge.GpioTab.IsEnabled, theme + " inline IP wizard");
            var wizard = ip.DetailContent.Content;
            ShowDocument(WelcomeTab);
            await Settle();
            Check(!bridge.IsVisible && WelcomeTab.IsSelected && interconnectLabel!.Text.EndsWith('*'),
                theme + " inactive interconnect document marks the draft");
            ShowDocument(Ag32InterconnectTab);
            await Settle();
            Check(bridge.IsVisible && ip.DetailContent.Content == wizard && ip.HasChanges && ip.Undo.IsEnabled,
                theme + " document switch preserves wizard, IP draft and undo history");
            bridge.Back();
            Click(ip.Versions);
            Check(ip.DetailContent.Content is ScrollViewer, theme + " inline version management");
            Click(ip.BackToDesign);
            Click(ip.Library);
            Check(ip.InDetail, theme + " inline IP library");
            bridge.Back();
            Click(ip.RunSelfTest);
            await Settle();
            Check(ip.DetailContent.Content is HdlWaveformView && System.Windows.Application.Current.Windows.Count == windows,
                theme + " self-test preview stays in the workbench");
            bridge.Back();
            bridge.GpioTab.IsSelected = true;
            Click(bridge.UndoButton);
            Click(bridge.ApplyButton);
            await Settle();
            Check(ip.IsVisible && ip.HasChanges && ip.Undo.IsEnabled && !ip.Manifest.Text.Contains("payload"),
                theme + " merged preview follows GPIO undo without losing IP history");
            var close = CloseWorkspaceTabAsync(Ag32InterconnectTab);
            Check(bridge.ExitNotice.IsVisible && !close.IsCompleted, theme + " protect unsaved IP on tab close");
            Click(bridge.KeepEditing);
            await close;
            Check(Ag32InterconnectTab.IsSelected && InterconnectDocument == bridge && ip.HasChanges,
                theme + " cancel close keeps the interconnect document");
            Click(ip.Undo);
            Check(!ip.HasChanges && !ip.Apply.IsEnabled, theme + " return to IP draft and undo");
            bridge.Back();
            Click(bridge.RedoButton);
            await Settle();
            Check(bridge.Links.Length == 3 && bridge.Wires.Children.Count > 0 && bridge.ApplyButton.IsEnabled,
                theme + " GPIO draft history survives inline navigation");
            var discard = ConfirmAg32DraftAsync("退出 IDE");
            Click(bridge.Discard);
            Check(await discard && !bridge.ExitNotice.IsVisible && bridge.Links.Length == 3,
                theme + " defer discard until all other documents have agreed to close");
        }

        async Task Settle()
        {
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ApplicationIdle);
            await Task.Delay(50);
        }
        void Save(FrameworkElement window, string name)
        {
            window.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(directory, name));
            png.Save(file);
        }
    }

    private static Ag32PinPlanSnapshot InterconnectSample(int banks = 1)
    {
        var gpio = Enumerable.Range(0, banks * 8).Select(i => $"GPIO{4 - i / 8}_{i % 8}")
            .Select(pin => new Ag32PinFunction(pin, "INOUT", pin)).ToArray();
        Ag32VerilogPort start = new("start", "INPUT", 0, 0);
        Ag32VerilogPort done = new("done", "OUTPUT", 0, 0);
        var snapshot = new Ag32PinPlanSnapshot("AG32VF303CCT6", "AGRV2KL48", "logic/pins.ve", "",
            [], gpio, [], new(8, 200, 100), [], true)
        {
            VerilogSourcePath = "logic/user_logic.v",
            VerilogPorts = [start, done, new("busy", "OUTPUT", 0, 0)],
            Interconnect = new([new("GPIO4_0", start), new("GPIO4_1", done)], new Dictionary<string, string>(),
                [], ["sys_clock", "bus_clock", "resetn", "stop"], [], true)
        };
        return snapshot;
    }

    private static Window CreateGallery()
    {
        var panel = new StackPanel { Margin = new(22) };
        panel.Children.Add(new TextBlock { Text = "工作台公共控件", FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 16) });
        panel.Children.Add(new TextBlock { Text = "普通输入" });
        panel.Children.Add(new TextBox { Text = "项目路径与中文说明 / project", Margin = new(0, 6, 0, 12) });
        panel.Children.Add(new TextBlock { Text = "密码输入" });
        panel.Children.Add(new PasswordBox { Password = "local-ui-fixture", Margin = new(0, 6, 0, 12) });
        panel.Children.Add(new ComboBox { ItemsSource = new[] { "器件与模板", "开发环境组件" }, SelectedIndex = 0, Margin = new(0, 0, 0, 12) });
        panel.Children.Add(new CheckBox { Content = "启用选项", IsChecked = true, Margin = new(0, 0, 0, 8) });
        panel.Children.Add(new CheckBox { Content = "不可用选项", IsEnabled = false, Margin = new(0, 0, 0, 12) });
        foreach (var (label, resource) in new[] { ("错误：保留原始诊断", "DiagnosticError"), ("警告：请检查设置", "DiagnosticWarning"), ("成功：操作已完成", "DiagnosticSuccess") })
        {
            var text = new TextBlock { Text = label, Margin = new(0, 0, 0, 6) };
            text.SetResourceReference(TextBlock.ForegroundProperty, resource);
            panel.Children.Add(text);
        }
        var bubble = AiTranscriptRenderer.CreateBubble("你", "自定义强调色下，聊天文字也使用正确的对比色。");
        bubble.Tag = "user-bubble";
        panel.Children.Add(bubble);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 10, 0, 0) };
        actions.Children.Add(new Button { Content = "不可用", IsEnabled = false, Margin = new(0, 0, 8, 0) });
        actions.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new(0, 0, 8, 0) });
        actions.Children.Add(new Button { Content = "主动作", IsDefault = true });
        panel.Children.Add(actions);
        return new Window { Title = "UI 风格核对", Width = 660, SizeToContent = SizeToContent.Height, Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner };
    }

    private static string ColorOf(Brush brush) => brush is SolidColorBrush solid ? "#" + solid.Color.R.ToString("X2") + solid.Color.G.ToString("X2") + solid.Color.B.ToString("X2") : "";

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, i)))
            {
                yield return child;
            }
        }
    }
}
