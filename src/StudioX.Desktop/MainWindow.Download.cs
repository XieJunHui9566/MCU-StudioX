namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

public partial class MainWindow
{
    private const string BoardBindingHint = "请在下载设置中按实物丝印或标签选择完整料号，点击“保存设置并读取绑定”。";
    private bool supportsDownload;
    private bool updatingDownloadPicker;
    private DownloadConfiguration? downloadConfiguration;

    // 仅在用户主动下载或调试时询问一次来源。打开、编译和后台检查不会启动厂商程序。
    private async Task<bool> EnsureVendorDriverAsync(DownloadConfiguration configuration, CancellationToken token)
    {
        if (currentProjectManifest?.Kind != ProjectKind.Vendor || !services.Downloads.NeedsGd32Driver(configuration))

        {
            return true;
        }
        token.ThrowIfCancellationRequested();
        var project = RequireProject();
        var picker = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "导入 GD32 下载驱动 · 选择含 plugins 的 GD32 Embedded Builder 1.5.13 目录"
        };
        if (picker.ShowDialog(this) != true)
        {
            Status.Text = "已取消导入 GD32 驱动，未连接探针。";
            return false;
        }
        Status.Text = "正在校验并导入 GD32 专用 OpenOCD…";
        await services.Downloads.ImportGd32DriverAsync(picker.FolderName, token);
        token.ThrowIfCancellationRequested();
        if (closing || closed || projectDirectory != project)
        {
            return false;
        }
        Log("GD32 驱动已校验并导入 StudioX 用户目录。");
        return true;
    }

    private void ApplyDownloadConfiguration(DownloadConfiguration? configuration)
    {
        // STC 使用串口 ISP；OpenOCD 烧录器列表与其互不通用。
        if (IsMx251Project || IsStcSdccProject || IsEspressifProject || IsZephyrProject || IsMicroPythonProject || IsArduinoProject || IsPicProject)
        {
            configuration = null;
        }
        updatingDownloadPicker = true;
        try
        {
            downloadConfiguration = configuration;
            supportsDownload = ProjectCapabilities.For(currentProjectManifest).Download && (IsPicProject || IsArduinoProject || IsMicroPythonProject || IsMx251Project || IsStcSdccProject || IsEspressifProject || configuration is not null);
            DownloadProbeLabel.Visibility = DownloadProbePicker.Visibility = IsPicProject || IsArduinoProject || IsMx251Project || IsStcSdccProject || IsEspressifProject || IsZephyrProject || IsMicroPythonProject ? Visibility.Collapsed : Visibility.Visible;
            var unavailable = !supportsDownload && currentProjectManifest is { Kind: ProjectKind.Pack or ProjectKind.CubeMx or ProjectKind.Vendor } project &&
                !IsStcSdccProject && !IsMx251Project && !IsEspressifProject
                ? OpenOcdService.UnavailableMessage(project) : null;
            var needsBoard = configuration?.NeedsBoardBinding == true;
            DownloadProbeLabel.Text = needsBoard ? "请先绑定芯片" : unavailable is null ? "烧录器" :
                currentProjectManifest?.Kind == ProjectKind.Vendor && !ProjectCapabilities.For(currentProjectManifest).Download
                    ? "仅支持编译" : "暂无下载配置";
            DownloadProbeLabel.ToolTip = needsBoard ? BoardBindingHint : unavailable;
            if (unavailable is not null)
            {
                DownloadProbePicker.Visibility = Visibility.Collapsed;
            }
            FitToolbar();
            DownloadProbePicker.ItemsSource = configuration?.OpenOcd.Probes;
            DownloadProbePicker.SelectedValue = configuration?.Options.ProbeId;
            var probe = configuration?.OpenOcd.Probes.Single(p => p.Id == configuration.Options.ProbeId);
            var connection = configuration is null ? "" :
                $"{probe!.DisplayName}{(configuration.Options.UseStLinkHla ? " HLA" : "")} · {probe.Transport.ToUpperInvariant()} · {Stm32SwdPolicy.SpeedKhz(configuration)} kHz";
            DownloadMenu.Header = IsArduinoProject ? "上传 Arduino 固件" : IsMicroPythonProject ? "下载 MicroPython 脚本" : "下载固件";
            DownloadButton.ToolTip = IsPicProject ? "保存、编译并通过 PICkit3 直接写入与校验 PIC16F877A；不备份板上原程序" : IsArduinoProject ? "保存并编译 Arduino sketch；明确选择 COM 串口、核对板型和固件后上传" : IsMicroPythonProject ? "保存并下载 MicroPython 脚本；首次使用请在下载页面选择 USB 串口。连接会中断板上程序。" :
                IsZephyrProject ? "Zephyr 自定义板卡的下载尚未接入。" :
                IsEspressifProject ? "保存、使用内置 SDK 编译并预检多映像布局；确认目标与 COM 端口后下载" :
                IsMx251Project ? ProjectCapabilities.For(currentProjectManifest).RuntimeWorkflow :
                IsStcSdccProject ? "保存、编译并通过普通串口 ISP 下载；完成后运行，不进入调试" :
                !ProjectCapabilities.For(currentProjectManifest).Download ? ProjectCapabilities.For(currentProjectManifest).Scope :
                configuration is null ? unavailable ?? "打开工程后选择烧录器" :
                $"保存、编译并下载 · {connection}";
            if (needsBoard)
            {
                DownloadButton.ToolTip = DownloadProbeLabel.ToolTip;
            }
            DownloadMenu.ToolTip = DownloadButton.ToolTip;
            DownloadSettingsButton.ToolTip = unavailable ?? (IsPicProject ? "选择 PICkit3 序列号与校验后运行方式" : IsArduinoProject ? "Arduino 工程与库管理；上传时明确选择 USB 串口" : IsMicroPythonProject ? "MicroPython 串口、脚本与 REPL" :
                IsZephyrProject ? "Zephyr 自定义板卡的调试器配置尚待板级适配。" :
                IsEspressifProject ? "ESP 下载设置：COM 端口与波特率" :
                IsMx251Project ? ProjectCapabilities.For(currentProjectManifest).Scope :
                IsStcSdccProject ? "STC 串口、时钟与下载设置" : "下载设置：速度与序列号");
            if (configuration?.RequiresBoardBinding == true)

            {
                DownloadSettingsButton.ToolTip = needsBoard ? BoardBindingHint :
                                    $"下载设置 · {configuration.Device.Id} · 绑定芯片 {configuration.BoundBoard} · 换板后请重新绑定";
            }
            DownloadSettingsMenu.ToolTip = DownloadSettingsButton.ToolTip;
            DownloadProbePicker.ToolTip = configuration is null ? "打开工程后选择该器件支持的烧录器" :
                $"{configuration.Device.Id} · {connection}\n选择按当前工程保存；速度与序列号可在下载设置中修改。";
        }
        finally
        {
            updatingDownloadPicker = false;
        }
        RefreshDebugUi();
        UpdateProjectActions(projectActionsBusy);
    }

    private async void DownloadProbe_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (updatingDownloadPicker || downloadConfiguration is not { } configuration ||
            DownloadProbePicker.SelectedItem is not DebugProbeDefinition probe || probe.Id == configuration.Options.ProbeId)
        {
            return;
        }
        await RunAsync(async token =>
        {
            try
            {
                // 更换烧录器时，旧烧录器的序列号和速度不能带到新驱动。
                var options = new DownloadOptions(probe.Id, probe.DefaultSpeedKhz);
                await services.Downloads.SaveOptionsAsync(RequireProject(), options, token);
                downloadConfiguration = configuration with
                {
                    Options = options
                };
                Status.Text = "烧录器已切换为 " + probe.DisplayName;
            }
            finally
            {
                ApplyDownloadConfiguration(downloadConfiguration);
            }
        });
    }

    private async void DownloadSettings_Click(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        var root = RequireProject();
        if (IsPicProject)
        {
            await ShowPicDownloadSettingsAsync(root, token);
            return;
        }
        if (IsArduinoProject)
        {
            await ShowArduinoManagerAsync(root, token);
            return;
        }
        if (IsMicroPythonProject)
        {
            ShowDocument(MicroPythonTab);
            return;
        }
        if (IsEspressifProject)
        {
            await ShowEspressifDownloadSettingsAsync(root, token);
            return;
        }
        if (IsMx251Project)
        {
            await ShowStcDownloadSettingsAsync(root, token);
            return;
        }
        if (IsStcSdccProject)
        {
            await ShowStcDownloadSettingsAsync(root, token);
            return;
        }
        var configuration = await services.Downloads.ConfigurationAsync(root, token);
        if (configuration is null)
        {
            return;
        }
        var dialog = new DownloadWindow(configuration) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Options is not { } options)
        {
            return;
        }
        if (dialog.BoardMarking is { } marking)
        {
            EnsureNoActiveDebug();
            if (!await EnsureVendorDriverAsync(configuration, token))
            {
                return;
            }
            if (services.Downloads.NeedsPy32Driver(configuration))
            {
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "导入普冉驱动 · 选择 PY32 GCC DFP 1.0.2 中的 openocd.zip",
                    Filter = "OpenOCD 压缩包|*.zip"
                };
                if (picker.ShowDialog(this) != true)
                {
                    Status.Text = "已取消导入驱动，未连接探针。";
                    return;
                }
                await services.Downloads.ImportPy32DriverAsync(picker.FileName, token);
            }
            if (projectDirectory != root || closing || closed)
            {
                return;
            }
            Status.Text = $"正在读取并核对 {marking} 芯片身份…";
            await services.Downloads.BindBoardAsync(root, options, marking, token);
        }
        await services.Downloads.SaveOptionsAsync(root, options, token);
        var saved = configuration.RequiresBoardBinding
            ? await services.Downloads.ConfigurationAsync(root, token)
            : configuration with
            {
                Options = options
            };
        if (projectDirectory != root || closing || closed)
        {
            return;
        }
        ApplyDownloadConfiguration(saved);
        if (dialog.BoardMarking is not null)
        {
            Status.Text = saved?.BoundBoard is { } board
                ? $"已绑定 {saved.Device.Id} · {board}。未写入固件。"
                : "未能确认当前工程的芯片绑定，请重新打开下载设置核对。";
            return;
        }
        Status.Text = saved?.NeedsBoardBinding == true ? "已保存探针设置。" + BoardBindingHint : "已保存当前工程的下载设置。";
    });

    // Options 的记录相等性包含完整的本机绑定指纹，界面显示的短指纹仅用于人工核对。
    private static void CheckDownloadSelection(DownloadConfiguration expected, DownloadConfiguration? actual)
    {
        if (actual is null || actual.Device.Id != expected.Device.Id || actual.Options != expected.Options ||
            actual.RequiresBoardBinding != expected.RequiresBoardBinding ||
            actual.OpenOcd.Probes.Single(p => p.Id == actual.Options.ProbeId) !=
            expected.OpenOcd.Probes.Single(p => p.Id == expected.Options.ProbeId))

        {
            throw new StudioXException("VENDOR_CHANGED", "目标芯片、绑定或烧录器设置发生变化，未开始下载。请重新核对。");
        }
    }

    private async void Download_Click(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        EnsureNoActiveDebug();
        var root = RequireProject();
        if (IsPicProject)
        {
            await DownloadPicAsync(root, token);
            return;
        }
        if (IsArduinoProject)
        {
            await DownloadArduinoAsync(root, token);
            return;
        }
        if (IsMicroPythonProject)
        {
            await DownloadMicroPythonAsync(root, token);
            return;
        }
        if (IsEspressifProject)
        {
            await DownloadEspressifAsync(root, token);
            return;
        }
        if (IsMx251Project)
        {
            await DownloadMx251Async(root, token);
            return;
        }
        if (IsStcSdccProject)
        {
            await DownloadStcAsync(root, token);
            return;
        }
        var configuration = await services.Downloads.ConfigurationAsync(root, token);
        if (configuration is null)
        {
            Status.Text = OpenOcdService.UnavailableMessage(await ProjectService.ReadAsync(root, token));
            return;
        }
        ApplyDownloadConfiguration(configuration);
        if (configuration.NeedsBoardBinding)
        {
            Status.Text = BoardBindingHint;
            return;
        }
        var options = configuration.Options;
        await SaveAllSourcesAsync(root, token);
        ShowBottom(0);
        BuildLog.Clear();
        var output = new Progress<string>(text => Log(text.TrimEnd('\r', '\n')));
        var build = await BuildWithSummaryAsync(root, token);
        if (build.LogPath is { } logPath)
        {
            Log("构建日志：" + logPath);
        }
        Log(build.Summary);
        if (!build.Success)
        {
            Status.Text = "编译失败，未启动下载。";
            return;
        }
        if (currentProjectManifest is not null && Ag32DeviceCatalog.Find(currentProjectManifest.DeviceId)?.CanMap == true)
        {
            currentProjectManifest = await ProjectService.ReadAsync(root, token);
            if (currentProjectManifest.PinMapping is null && currentProjectManifest.Logic is null)
            {
                await ShowAg32PinMappingAsync(token);
                Status.Text = "该 AG32 工程尚未启用 VE 映射。请先启用并编译映射，再下载固件与映射。";
                Log(Status.Text);
                return;
            }
            if (currentProjectManifest.PinMapping is not null || currentProjectManifest.Logic is not null)
            {
                var preview = await services.Downloads.PreviewAsync(root, options, token);
                var probeName = preview.Configuration.OpenOcd.Probes.FirstOrDefault(probe => probe.Id == options.ProbeId)?.DisplayName ?? options.ProbeId;
                var details = $"目标：{preview.Configuration.Device.Id}\n烧录器：{probeName} · {options.SpeedKhz} kHz"
                    + (string.IsNullOrWhiteSpace(options.Serial) ? "" : $" · 序列号 {options.Serial}")
                    + "\n\n" + string.Join("\n\n", preview.Images.Select(image =>
                        $"{image.Role}：{image.RelativePath}\n地址：0x{image.Address:X8} · {image.Bytes} 字节\nSHA-256：{image.Sha256}"))
                    + $"\n\n布局 SHA-256：{preview.ApprovalSha256}\n\n将按两个镜像范围擦写、分别校验并复位运行；不修改选项字节。";
                Log(details);
                token.ThrowIfCancellationRequested();
                if (closing || closed || projectDirectory != root)
                {
                    return;
                }
                EnsureNoActiveDebug();
                if (editorDocuments.Any(document => document.IsDirty))
                {
                    Status.Text = "编译期间出现未保存的编辑。请保存后重新下载。";
                    Log(Status.Text);
                    return;
                }
                Status.Text = "正在下载与校验 MCU 固件及 VE 映射…";
                var approvedResult = await services.Downloads.DownloadApprovedAsync(root, options,
                    preview.Configuration.Device.Id, preview.ApprovalSha256, output, token);
                await Dispatcher.InvokeAsync(() =>
                {
                }, System.Windows.Threading.DispatcherPriority.Background);
                Log("下载日志：" + approvedResult.LogPath);
                Log(approvedResult.Summary);
                Status.Text = approvedResult.Summary;
                return;
            }
        }
        DownloadReport result;
        if (currentProjectManifest?.Kind == ProjectKind.Vendor || configuration.RequiresBoardBinding)
        {
            if (!await EnsureVendorDriverAsync(configuration, token))
            {
                return;
            }
            var preview = await services.Downloads.PreviewAsync(root, options, token);
            CheckDownloadSelection(configuration, preview.Configuration);
            var deviceId = preview.Configuration.Device.Id;
            // 原生器件包的工程型号可能是容量组，绑定后按本次预检的实物料号确认。
            if (projectDirectory != root || closing || closed ||
                currentProjectManifest is { Kind: ProjectKind.Vendor } vendor && vendor.DeviceId != deviceId)

            {
                throw new StudioXException("VENDOR_CHANGED", "工程目标变化，未开始下载。请重新打开并核对工程。");
            }
            var details = $"目标 {deviceId} · {options.ProbeId} · {Stm32SwdPolicy.SpeedKhz(preview.Configuration)} kHz" +
                (string.IsNullOrWhiteSpace(options.Serial) ? "\n" : $" · 序列号 {options.Serial}\n") +
                (configuration.BoundBoard is { } board ? $"绑定芯片 {board}\n" : "") +
                (preview.Configuration.PartitionDescription is { } range ? range + "\n" : "") +
                $"固件 {preview.ImageBytes:N0} 字节\nSHA-256  {preview.ApprovalSha256}\n\n" +
                "芯片标识和容量可能由多个型号共用。请核对实物完整丝印，确认擦写并校验该固件？";
            if (MessageBox.Show(this, details, "核对目标并下载", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                Status.Text = "已取消下载。";
                return;
            }
            CheckDownloadSelection(preview.Configuration, await services.Downloads.ConfigurationAsync(root, token));
            EnsureNoActiveDebug();
            if (editorDocuments.Any(document => document.IsDirty) || closing || closed || projectDirectory != root)

            {
                throw new StudioXException("VENDOR_CHANGED", "确认期间工程已变化，未开始下载。");
            }
            Status.Text = "正在下载与校验…";
            result = await services.Downloads.DownloadApprovedAsync(root, options, deviceId, preview.ApprovalSha256, output, token);
        }
        else
        {
            Status.Text = "正在下载与校验…";
            result = await services.Downloads.DownloadAsync(root, options, output, token);
        }
        await Dispatcher.InvokeAsync(() =>
        {
        }, System.Windows.Threading.DispatcherPriority.Background);
        Log("下载日志：" + result.LogPath);
        Log(result.Summary);
        Status.Text = result.Summary;
    });
}
