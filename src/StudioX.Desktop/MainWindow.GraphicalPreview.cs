namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Application.Editing;
using StudioX.Engine;

public partial class MainWindow
{
    /// <summary>只在新建的验收目录制作示例。模拟厂商写回，不启动外部图形软件、硬件或付费服务。</summary>
    internal async Task RenderGraphicalProjectPreviewAsync(string directory)
    {
        var root = Path.Combine(directory, "图形工程");
        if (Directory.Exists(root))
        {
            throw new InvalidOperationException("Use a new output directory.");
        }
        var token = CancellationToken.None;
        async Task Write(string name, string text)
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, text);
        }
        var checks = new List<string>();
        void Check(bool value, string check)
        {
            if (!value)
            {
                throw new InvalidOperationException(check + "  " + Status.Text + "  " + BuildLog.Text);
            }
            checks.Add(check);
        }
        const string config = """
            Mcu.CPN=STM32F103C8T6
            ProjectManager.ProjectName=Workbench
            ProjectManager.KeepUserCode=true
            Mcu.IP0=USART1
            Mcu.IP1=TIM2
            Mcu.IP2=RCC
            USART1.BaudRate=115200
            TIM2.Prescaler=71
            TIM2.Period=999
            PA9.Signal=USART1_TX
            PA10.Signal=USART1_RX
            PA5.Signal=GPIO_Output
            RCC.SYSCLKFreq_Value=72000000
            RCC.HCLKFreq_Value=72000000
            NVIC.USART1_IRQn=true\:0\:0\:false\:false\:true\:true\:true\:true
            """;
        const string main = """
            volatile int huart1;
            void MX_USART1_UART_Init(void) { huart1 = 1; }
            /* USER CODE BEGIN 0 */
            int sensor = 3;
            /* USER CODE END 0 */
            int main(void) {
                MX_USART1_UART_Init();
                /* USER CODE BEGIN WHILE */
                while (1) {
                    /* USER CODE END WHILE */
                    huart1++;

                    sensor++;
                    /* USER CODE BEGIN 3 */
                }
                /* USER CODE END 3 */
            }
            """;
        const string entry = "Core/Src/main.c";
        await Write("Workbench.ioc", config);
        await Write(entry, main);
        await Write("CMakeLists.txt", """
            cmake_minimum_required(VERSION 3.24)
            project(Workbench LANGUAGES C)
            add_executable(Workbench Core/Src/main.c)
            target_link_options(Workbench PRIVATE -nostdlib -Wl,-e,main)
            add_subdirectory(cmake/stm32cubemx)
            """);
        await Write("cmake/gcc-arm-none-eabi.cmake", """
            set(CMAKE_SYSTEM_NAME Generic)
            set(CMAKE_SYSTEM_PROCESSOR arm)
            set(CMAKE_C_COMPILER arm-none-eabi-gcc)
            set(CMAKE_TRY_COMPILE_TARGET_TYPE STATIC_LIBRARY)
            set(CMAKE_EXECUTABLE_SUFFIX_C .elf)
            set(CMAKE_C_FLAGS "-mcpu=cortex-m3 -mthumb")
            """);
        await Write("cmake/stm32cubemx/CMakeLists.txt", "target_compile_definitions(Workbench PRIVATE STM32F103xB)\n");
        await Write("Application/sensor.c", "#include \"sensor.h\"\nint sensor_read(void) { return CHANNELS; }\n");
        await Write("BSP/Inc/sensor.h", "int sensor_read(void);\n");
        await services.CubeMx.ImportAsync(root);
        await OpenFromCommandLineAsync(root);
        Check(AutoGitMenu.IsChecked && await services.ProjectGit.IsEnabledAsync(), "automatic Git enabled by default");
        if (!Directory.Exists(Path.Combine(root, ".git")) && !Directory.EnumerateFileSystemEntries(directory, ".git").Any())
        {
            // 在源码仓库中运行预览时不得嵌套建仓。
            var parent = Directory.GetParent(root);
            while (parent != null && !Path.Exists(Path.Combine(parent.FullName, ".git")))
            {
                parent = parent.Parent;
            }
            Check(parent != null, "existing parent repository retained");
        }
        await OpenSourceAsync("Workbench.ioc", token);
        var beforeLaunch = await ConfigurationSourceProtection.CaptureForLaunchAsync(services.Files, services.LocalHistory,
            root, currentProjectManifest!, ["Workbench.ioc"], token);
        var risk = beforeLaunch.SourceRisk ?? throw new InvalidOperationException("Missing launch warning.");
        await HighlightCubeMxRiskAsync(risk, token);
        Check(activeEditor?.Source.RelativePath == entry && SourceEditor.SelectedText == "huart1++;" && risk.Count == 2,
            "warning jumps from another tab and selects only the first risk");
        var typography = typographySettings;
        async Task Shot(FrameworkElement element, string name)
        {
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            Render(element, Path.Combine(directory, name + ".png"));
        }
        async Task ShowRiskAsync(string name)
        {
            var dialog = new CubeMxRiskWindow(risk, null)
            {
                Owner = this,
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -18000
            };
            dialog.Show();
            try
            {
                dialog.UpdateLayout();
                Check(dialog.LocationLabel.Text.Contains("共 2 处", StringComparison.Ordinal) &&
                    dialog.ReturnButton.IsDefault && dialog.ReturnButton.IsCancel, "warning position, count and safe default " + name);
                await Shot(dialog, name);
            }
            finally
            {
                dialog.Close();
            }
        }
        await ShowRiskAsync("risk");
        Check(SourceEditor.SelectedText == "huart1++;", "dismissed warning retains selection");
        await Shot(this, "location");
        await ShowGitSnapshotsAsync();
        var view = (GitSnapshotView)GitSnapshotsHost.Content;
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
        Check(GitGraphTab.IsSelected && GitSnapshotsHost.IsVisible && GitGraph.Visibility == Visibility.Collapsed,
            "recovery opens within Git");
        await CaptureGraphicalAsync(view, token);
        Check(view.Report?.Files >= 6, "saved recovery point");
        if (Directory.Exists(Path.Combine(root, ".git")))

        {
            Check(view.Report!.Git?.Branch == "main" && view.Report.Git.Head == null, "unborn branch, no auto commit");
        }
        await Shot(view, "snapshot");
        var plan = await GraphicalSources.SaveAsync(root, GraphicalSourcesSettings.Default with
        {
            Enabled = true,
            Definitions = ["CHANNELS=4"]
        }, token);
        Build_Click(this, new RoutedEventArgs());
        await pendingOperation;
        Check(guideBuild?.Success == true && (await GraphicalProjectService.UnlistedAsync(root, plan, token)).Length == 0,
            "managed source build preserved");
        await projectSyncTask;
        await Write("Workbench.ioc", config.Replace("72000000", "64000000", StringComparison.Ordinal)
            .Replace("USART1_TX", "GPIO_Output", StringComparison.Ordinal));
        await Write(entry, main.Replace("int sensor = 3;", "", StringComparison.Ordinal));
        await Task.Delay(550);
        await projectSyncTask;
        await ShowGitSnapshotsAsync();
        var review = await services.GraphicalProjects.ReviewAsync(root, currentProjectManifest!, token);
        Check(view.Report?.AtRisk == 1 && review.Hardware.Impacts.Count >= 2, "regeneration risks and background impacts");
        ApplyTheme(ThemeService.Light);
        view.Changes.SelectedItem = view.Changes.Items.OfType<GitSnapshotView.FileRow>().Single(r => r.Change.Path == entry);
        Check(view.SelectedRegion == "0" && view.Region.SelectedItem?.ToString() == "用户区 0",
            "prefer a recoverable user area over the whole file");
        await PreviewGraphicalAsync(view, false, token);
        Check(view.Recovery is { Region: "0", CanRestore: true } && view.Recovery.Proposed.Contains("int sensor = 3;", StringComparison.Ordinal),
            "user area preview");
        await Shot(view, "recovery");
        ApplyTheme(ThemeService.Dark with
        {
            Id = "studiox.graphical.test",
            Colors = new(ThemeService.Dark.Colors)
            {
                ["Accent"] = "#B8E986",
                ["OnAccent"] = "#163020"
            }
        });
        ApplyTypography(typography with
        {
            FontSize = 24
        });
        await Shot(view, "large");
        await ShowRiskAsync("large-risk");
        ApplyTypography(typography);
        ApplyTheme(ThemeService.Dark);
        using (services.Builds.AcquireMaintenance(token))

        {
            await services.GraphicalProjects.Snapshots.RestoreAsync(root, view.Recovery!, token);
        }
        await ResynchronizeProjectFilesAsync(token);
        Check(FindEditor(entry)?.Buffer.Text == main, "restored disk and editor");
        await Write("Workbench.ioc", config.Replace("STM32F103C8T6", "STM32F407ZGT6", StringComparison.Ordinal));
        review = await services.GraphicalProjects.ReviewAsync(root, currentProjectManifest!, token);
        Check(!review.Project.TargetCurrent && review.Hardware.Resources.Count == 0 &&
            review.Snapshot != null, "device mismatch retains recovery without claiming pins");
        await Write("Workbench.ioc", config);
        await File.WriteAllBytesAsync(Path.Combine(root, "oversize.c"), new byte[4 * 1024 * 1024 + 1]);
        await ShowGitSnapshotsAsync();
        Check(!view.Capture.IsEnabled && !view.Apply.IsEnabled && view.Message.Text.Contains("超限", StringComparison.Ordinal),
            "failed comparison keeps restoration disabled");
        CloseGitSnapshots();
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
        Check(GitGraph.Visibility == Visibility.Visible && GitGraph.SnapshotsButton.IsVisible, "return to Git graph");
        await GitGraph.EnsureLoadedAsync();
        await Shot(GitGraph, "graph");
        await CloseProjectAsync(token);
        Check(GitSnapshotsHost.Content == null && !GitSnapshotsMenu.IsEnabled && graphicalHints == null, "project close releases state");
        AutoGitMenu.IsChecked = false;
        AutoGit_Click(AutoGitMenu, new RoutedEventArgs());
        for (var i = 0; !AutoGitMenu.IsEnabled && i < 100; i++)
        {
            await Task.Delay(20);
        }
        await LoadAutoGitAsync(token);
        Check(AutoGitMenu.IsEnabled && !AutoGitMenu.IsChecked && !await services.ProjectGit.IsEnabledAsync(),
            "Tools menu persists automatic Git opt-out");
        await File.WriteAllLinesAsync(Path.Combine(directory, "result.txt"), checks);
    }
}
