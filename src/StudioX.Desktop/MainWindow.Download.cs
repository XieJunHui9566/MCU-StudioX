namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Engine;
using StudioX.Packages;

public partial class MainWindow
{
    private bool supportsDownload;
    private bool updatingDownloadPicker;
    private DownloadConfiguration? downloadConfiguration;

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
            var unavailable = !supportsDownload && currentProjectManifest is { Kind: ProjectKind.Pack or ProjectKind.CubeMx } project &&
                !IsStcSdccProject && !IsMx251Project && !IsEspressifProject
                ? OpenOcdService.UnavailableMessage(project) : null;
            DownloadProbeLabel.Text = unavailable is null ? "烧录器" : "暂无下载配置";
            DownloadProbeLabel.ToolTip = unavailable;
            if (unavailable is not null)
            {
                DownloadProbePicker.Visibility = Visibility.Collapsed;
            }
            FitToolbar();
            DownloadProbePicker.ItemsSource = configuration?.OpenOcd.Probes;
            DownloadProbePicker.SelectedValue = configuration?.Options.ProbeId;
            var probe = configuration?.OpenOcd.Probes.Single(p => p.Id == configuration.Options.ProbeId);
            DownloadMenu.Header = IsArduinoProject ? "上传 Arduino 固件" : IsMicroPythonProject ? "下载 MicroPython 脚本" : "下载固件";
            DownloadButton.ToolTip = IsPicProject ? "保存、编译并通过 PICkit3 直接写入与校验 PIC16F877A；不备份板上原程序" : IsArduinoProject ? "保存并编译 Arduino sketch；明确选择 COM 串口、核对板型和固件后上传" : IsMicroPythonProject ? "保存并下载 MicroPython 脚本；首次使用请在下载页面选择 USB 串口。连接会中断板上程序。" :
                IsZephyrProject ? "Zephyr 自定义板卡的下载尚未接入。" :
                IsEspressifProject ? "保存、使用内置 SDK 编译并预检多映像布局；确认目标与 COM 端口后下载" :
                IsMx251Project ? ProjectCapabilities.For(currentProjectManifest).RuntimeWorkflow :
                IsStcSdccProject ? "保存、编译并通过普通串口 ISP 下载；完成后运行，不进入调试" :
                !ProjectCapabilities.For(currentProjectManifest).Download ? ProjectCapabilities.For(currentProjectManifest).Scope :
                configuration is null ? unavailable ?? "打开工程后选择烧录器" :
                $"保存、编译并下载 · {probe!.DisplayName} · {configuration.Options.SpeedKhz} kHz";
            DownloadMenu.ToolTip = DownloadButton.ToolTip;
            DownloadSettingsButton.ToolTip = unavailable ?? (IsPicProject ? "选择 PICkit3 序列号与校验后运行方式" : IsArduinoProject ? "Arduino 工程与库管理；上传时明确选择 USB 串口" : IsMicroPythonProject ? "MicroPython 串口、脚本与 REPL" :
                IsZephyrProject ? "Zephyr 自定义板卡的调试器配置尚待板级适配。" :
                IsEspressifProject ? "ESP 下载设置：COM 端口与波特率" :
                IsMx251Project ? ProjectCapabilities.For(currentProjectManifest).Scope :
                IsStcSdccProject ? "STC 串口、时钟与下载设置" : "下载设置：速度与序列号");
            DownloadSettingsMenu.ToolTip = DownloadSettingsButton.ToolTip;
            DownloadProbePicker.ToolTip = configuration is null ? "打开工程后选择该器件支持的烧录器" :
                $"{configuration.Device.Id} · {probe!.DisplayName} · {probe.Transport.ToUpperInvariant()} · {configuration.Options.SpeedKhz} kHz\n选择按当前工程保存；速度与序列号可在下载设置中修改。";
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
        await services.Downloads.SaveOptionsAsync(root, options, token);
        ApplyDownloadConfiguration(configuration with
        {
            Options = options
        });
        Status.Text = "已保存当前工程的下载设置。";
    });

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
        Status.Text = "正在下载与校验…";
        var result = await services.Downloads.DownloadAsync(root, options, output, token);
        await Dispatcher.InvokeAsync(() =>
        {
        }, System.Windows.Threading.DispatcherPriority.Background);
        Log("下载日志：" + result.LogPath);
        Log(result.Summary);
        Status.Text = result.Summary;
    });
}
