namespace StudioX.Desktop;

using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

public partial class MainWindow : Window
{
    private readonly WorkbenchService services;
    private InstalledPack[] installedPacks = [];
    private string? projectDirectory;
    private ThemeDefinition currentTheme = ThemeService.Dark;
    private CancellationTokenSource? operationCancellation;
    private Task pendingOperation = Task.CompletedTask;
    private bool closing;
    private bool closed;
    private readonly ProjectTransitionCoordinator projectTransitions;

    public MainWindow(WorkbenchService services)
    {
        this.services = services;
        InitializeComponent();
        ToolInventory.IsVisibleChanged += ToolInventory_VisibilityChanged;
        InitializeBuildOutput();
        projectTransitions = CreateProjectTransitionCoordinator();
        InitializeSimulation();
        InitializeBuildSettings();
        InitializeEspressifModuleSettings();
        InitializeStcIsp();
        InitializeAg32PinPlanning();
        InitializeHdlSchematic();
        InitializeHdlWorkflow();
        SerialView.Attach(services.Serial);
        MicroPythonPanel.Attach(services.MicroPython, services.Files);
        MicroPythonPanel.DownloadRequested = () => RunAsync(token => DownloadMicroPythonAsync(RequireProject(), token));
        MicroPythonPanel.StateChanged += () => UpdateProjectActions(projectActionsBusy);
        SerialPlotView.Attach(services.SerialPlot);
        OpenOcdPlotPanel.Attach(services.OpenOcdPlot);
        ProjectTerminal.Attach(services.Terminal);
        GitGraph.Attach(services.GitGraph);
        GitGraph.LogDiagnostic = Log;
        // 协作页可以单独打开其他仓库，工程名旁只显示所属仓库已读到的分支。
        GitGraph.BranchChanged += branch => HeaderBranch.Text =
            !string.IsNullOrEmpty(branch) && GitGraph.RepositoryDirectory is { } repository && GitGraphAffectsOpenProject(repository)
                ? branch : "Git";
        GitGraph.ExecuteOperationAsync = RunAsync;
        GitGraph.MutationStateChanged = active => CancelButton.IsEnabled = !active && operationCancellation is not null;
        GitGraph.BeforeStageAsync = PrepareGitStageAsync;
        GitGraph.BeforeWorkingTreeChangeAsync = PrepareGitWorkingTreeChangeAsync;
        GitGraph.WorkingTreeChangedAsync = ApplyGitWorkingTreeChangeAsync;
        GitHubWorkspace.Attach(services.GitHubAccounts, services.GitGraph, services.GitHubPullRequests);
        GitHubWorkspace.SelectedAccountChanged += GitHubSelectedAccountChanged;
        GitHubWorkspace.RepositoryValidated += GitHubRepositoryValidated;
        GitHubWorkspace.LogDiagnostic = Log;
        GitHubWorkspace.BeforeWorkingTreeChangeAsync = PrepareGitHubWorkingTreeChangeAsync;
        GitHubWorkspace.WorkingTreeChangedAsync = ApplyGitHubWorkingTreeChangeAsync;
        GitHubWorkspace.OpenClonedRepositoryAsync = OpenClonedGitHubRepositoryAsync;
        InitializeEditor();
        InitializePlugins();
        InitializeSplitEditors();
        InitializeWorkbenchSizing();
        InitializeProductivity();
        InitializeAiScenarios();
        Activated += (_, _) => QueueRecentPrune();
    }

    public async Task InitializeAsync(bool loadGitHubAccounts = true)
    {
        editorPersistenceEnabled = loadGitHubAccounts;
        if (loadGitHubAccounts)
        {
            try
            {
                await LoadWorkbenchLayoutAsync();
            }
            catch (Exception ex)
            {
                Log("布局恢复失败：" + ex);
            }
        }
        async Task RestoreWorkspaceAsync(CancellationToken token)
        {
            // 首页记录与器件仓库无关，优先显示；不扫描工程目录或校验所有 SDK。
            try
            {
                await RefreshRecentAsync(token);
            }
            catch (Exception ex)
            {
                Log("最近工程读取失败：" + ex.Message);
            }
            try
            {
                var theme = await services.Themes.LoadAsync(token);
                BitmapImage? prepared = null;
                if (theme.Artwork is { } artwork)
                {
                    try
                    {
                        prepared = await Task.Run(() => DecodeThemeArtwork(services.Themes.Artwork.Read(artwork)), token);
                    }
                    catch (Exception error) when (IsArtworkError(error))
                    {
                        Log("氛围背景加载失败，保留配色：" + error);
                        theme = theme with
                        {
                            Artwork = null
                        };
                    }
                }
                ApplyTheme(theme, prepared);
            }
            catch (Exception ex)
            {
                Log("主题恢复失败，使用默认主题：" + ex.Message);
                ApplyTheme(ThemeService.Dark);
            }
            try
            {
                var saved = await services.EditorSettings.LoadAsync(token);
                var readable = TextFontCatalog.Recover(saved);
                ApplyEditorSettings(readable);
                if (readable != saved)
                {
                    await services.EditorSettings.SaveAsync(readable, token);
                    Log($"代码字体 {saved.FontFamily} 无法正常显示文本，已恢复为 {readable.FontFamily}。");
                }
            }
            catch (Exception ex)
            {
                Log("编辑器设置恢复失败：" + ex);
                ApplyEditorSettings(new());
            }
            try
            {
                var saved = await services.Typography.LoadAsync(token);
                var readable = TextFontCatalog.Recover(saved);
                ApplyTypography(readable);
                if (readable != saved)
                {
                    await services.Typography.SaveAsync(readable, token);
                    Log($"界面字体 {saved.FontFamily} 无法正常显示文本，已恢复为 {readable.FontFamily}。");
                }
            }
            catch (Exception ex)
            {
                Log("界面字体恢复失败：" + ex);
                ApplyTypography(new());
            }
            LogFontDiagnostics();
            try
            {
                var background = await services.Appearance.LoadAsync(token);
                var image = background.Kind == BackgroundKind.Image
                    ? await LoadWallpaperAsync(services.Appearance, background, token) : null;
                token.ThrowIfCancellationRequested();
                ApplyBackground(background, image);
            }
            catch (Exception ex)
            {
                Log("背景恢复失败：" + ex.Message);
                Status.Text = "背景不可用，可在外观设置中重新选择。";
            }
        }
        await RunAsync(async token =>
        {
            await LoadAutoGitAsync(token);
            await RestoreWorkspaceAsync(token);
            PluginPicker.ItemsSource = services.PluginManifests.ToArray();
            await PluginManager.RefreshAsync(token);
            await ReloadPluginWorkspaceAsync(token);
            try
            {
                // 隔离截图与启动验证不读取系统凭据，避免将真实账号带入公开图片。
                if (loadGitHubAccounts)
                {
                    await GitHubWorkspace.RefreshAccountsForChromeAsync(token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log("GitHub 账号状态读取失败：" + ex.Message);
            }
        });
        QueueRecentPrune();
    }

    public void ApplyTheme(ThemeDefinition theme) => ApplyTheme(theme, null);

    private void ApplyTheme(ThemeDefinition theme, BitmapImage? prepared)
    {
        ThemeService.Validate(theme);
        foreach (var (key, value) in theme.Colors)
        {
            System.Windows.Application.Current.Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        }
        System.Windows.Application.Current.Resources[SystemColors.ControlBrushKey] = System.Windows.Application.Current.Resources["Surface"];
        currentTheme = theme;
        ApplyThemeArtwork(theme, prepared);
        DiagnosticPalette.Apply(theme);
        agentChangesView?.RefreshTheme();
        BuildLog.RefreshTheme();
        DeviceLog.RefreshTheme();
        RefreshSurfaceBrushes();
        ApplyEditorTheme();
        RefreshFileIconTheme();
        var assemblyBackground = (Color)ColorConverter.ConvertFromString(theme.Colors["Background"]);
        buildAssembly.RefreshTheme(assemblyBackground.R + assemblyBackground.G + assemblyBackground.B < 420);
        Plot.InvalidateVisual();
        SerialPlotView.RefreshTheme();
        OpenOcdPlotPanel.RefreshTheme();
    }
    private async Task RefreshPacksAsync(CancellationToken token, bool preserveSelection = false)
    {
        // 浏览只校验目录元数据；完整 SDK 校验留在导入、覆盖清理与创建工程前。
        var catalog = await services.Packs.ListCatalogAsync(token);
        if (!preserveSelection)
        {
            requestedIdfVersion = null;
        }
        // 目录重建后暂停使用上一轮的收藏选项，避免指向刚被移除的包。
        mcuFavoritesLoaded = false;
        UpdateMcuFavoriteControls();
        // 目录读取期间允许用户继续选择；在实际重建列表前采集最新选择。
        var vendorId = preserveSelection ? (VendorPicker.SelectedItem as ManufacturerOption)?.Id : null;
        var packId = preserveSelection ? (PackPicker.SelectedItem as InstalledPack)?.Manifest.Id : null;
        var packVersion = preserveSelection ? (PackPicker.SelectedItem as InstalledPack)?.Manifest.Version : null;
        var deviceId = preserveSelection ? (DevicePicker.SelectedItem as DeviceDefinition)?.Id : null;
        var templateId = preserveSelection ? (TemplatePicker.SelectedItem as ProjectTemplate)?.Id : null;
        var arduinoBoardId = preserveSelection ? (ArduinoBoardPicker.SelectedItem as StudioX.Engine.Arduino.ArduinoBoard)?.Id : null;
        var search = preserveSelection ? DeviceSearch.Text : "";
        // 完整目录用于明确的 SDK 版本选择；器件包下拉框单独按 ID 合并。
        installedPacks = catalog
            .OrderBy(p => p.Manifest.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(p => p.Manifest.Version, Comparer<string>.Create(PackVersion.Compare)).ToArray();
        VendorPicker.SelectedIndex = -1;
        VendorPicker.ItemsSource = installedPacks.Select(PackManufacturer)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)
            .Select(ManufacturerOption.FromId).ToArray();
        VendorPicker.IsEnabled = installedPacks.Length > 0;
        FilterPacks();
        if (preserveSelection && vendorId is not null)
        {
            VendorPicker.SelectedItem = VendorPicker.Items.Cast<ManufacturerOption>()
                .FirstOrDefault(vendor => vendor.Id == vendorId);
            if (packId is not null)
            {
                SelectPack(installedPacks
                    .FirstOrDefault(pack => pack.Manifest.Id == packId && pack.Manifest.Version == packVersion)
                    ?? PackPicker.Items.Cast<InstalledPack>().Where(pack => pack.Manifest.Id == packId)
                        .OrderByDescending(pack => pack.Manifest.Version, Comparer<string>.Create(PackVersion.Compare)).FirstOrDefault());
                DeviceSearch.Text = search;
                DevicePicker.SelectedItem = DevicePicker.Items.Cast<DeviceDefinition>()
                    .FirstOrDefault(device => device.Id == deviceId);
                TemplatePicker.SelectedItem = TemplatePicker.Items.Cast<ProjectTemplate>()
                    .FirstOrDefault(template => template.Id == templateId);
                ArduinoBoardPicker.SelectedItem = ArduinoBoardPicker.Items.Cast<StudioX.Engine.Arduino.ArduinoBoard>()
                    .FirstOrDefault(board => board.Id == arduinoBoardId);
            }
        }
        SelectNewProjectAg32Device();
        await RefreshMcuFavoritesAsync(token);
    }
    private static string PackManufacturer(InstalledPack pack)
    {
        var vendor = pack.Manifest.Vendor.Trim();
        // 仅归一化已知包的厂商署名；不按型号猜厂商，也不改写包内容。
        if (vendor.Equals("STMicroelectronics / StudioX templates", StringComparison.OrdinalIgnoreCase))
        {
            return "STMicroelectronics";
        }
        if (vendor.Equals("STC / 宏晶科技", StringComparison.OrdinalIgnoreCase))
        {
            return "STC";
        }
        return vendor;
    }
    private void VendorPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PackPicker is null || PackageStatus is null)
        {
            return;
        }
        FilterPacks();
    }
    private void FilterPacks()
    {
        var manufacturer = VendorPicker.SelectedItem as ManufacturerOption;
        var vendor = manufacturer?.Id;
        PackPicker.SelectedIndex = -1;
        var latestPacks = PackCatalogPolicy.SelectLatestVersions(installedPacks);
        PackPicker.ItemsSource = latestPacks.Where(p =>
            string.Equals(PackManufacturer(p), vendor, StringComparison.OrdinalIgnoreCase)).ToArray();
        PackPicker.IsEnabled = PackPicker.Items.Count > 0;
        DeviceSearch.Clear();
        FilterDevices();
        PackageStatus.Text = installedPacks.Length == 0
            ? "尚未安装器件包。请导入 StudioX 格式 1 的 .mcupack。"
            : vendor is null
                ? $"已安装 {VendorPicker.Items.Count} 家厂商的 {latestPacks.Count} 个器件包。请先选择器件厂商。"
                : $"{manufacturer!.DisplayName} · {PackPicker.Items.Count} 个器件包。请选择器件包、芯片型号与工程模板。";
    }
    private void SelectPack(InstalledPack? pack)
    {
        VendorPicker.SelectedItem = pack is null ? null : VendorPicker.Items.Cast<ManufacturerOption>()
            .Single(v => string.Equals(v.Id, PackManufacturer(pack), StringComparison.OrdinalIgnoreCase));
        if (pack is null)
        {
            PackPicker.SelectedItem = null;
            return;
        }
        // 明确切换 SDK 时替换同 ID 的唯一选项，不把多个包版本重新塞回下拉框。
        var selected = installedPacks.Single(p => p.Manifest.Id == pack.Manifest.Id && p.Manifest.Version == pack.Manifest.Version);
        PackPicker.ItemsSource = PackPicker.Items.Cast<InstalledPack>()
            .Select(p => p.Manifest.Id == selected.Manifest.Id ? selected : p).ToArray();
        PackPicker.SelectedItem = selected;
    }
    private async Task<InstalledPack> ImportPackForSelectionAsync(string archive, CancellationToken token)
    {
        var pack = await services.Packs.ImportAsync(archive, token);
        await PrunePackVersionsAsync(token);
        await RefreshPacksAsync(token);
        var current = PackCatalogPolicy.SelectLatestVersions(installedPacks).Single(p => p.Manifest.Id == pack.Manifest.Id);
        if (newProjectAg32Configuration is null)
        {
            SelectPack(current);
            PackageStatus.Text = current.Manifest.Version == pack.Manifest.Version
                ? $"已导入 {current.Manifest.DisplayName} {current.Manifest.Version}。请选择芯片和模板。"
                : $"已选择最新的 {current.Manifest.DisplayName} {current.Manifest.Version}。请选择芯片和模板。";
        }
        else
        {
            PackageStatus.Text = $"已导入 {pack.Manifest.DisplayName} {pack.Manifest.Version}。";
        }
        return current;
    }
    private async void ImportPack_Click(object sender, RoutedEventArgs e)
    {
        if (projectDirectory is not null)
        {
            await ShowProjectDetailsAsync();
        }
        else
        {
            SetProjectDetailsMode(null);
            ShowDocument(PackagesTab);
            await RunAsync(token => RefreshPacksAsync(token));
        }
        var dialog = new OpenFileDialog { Filter = "StudioX 芯片包|*.mcupack" };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        await RunAsync(async token =>
        {
            if (projectDirectory is null)
            {
                await ImportPackForSelectionAsync(dialog.FileName, token);
                Log(PackageStatus.Text);
            }
            else
            {
                var pack = await services.Packs.ImportAsync(dialog.FileName, token);
                Status.Text = $"已导入 {pack.Manifest.DisplayName} {pack.Manifest.Version}，可在新建工程时选择。当前工程配置保持不变。";
                Log(Status.Text);
            }
        });
    }
    private void PackPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DevicePicker is null || TemplatePicker is null)
        {
            return;
        }
        if (DeviceSearch is not null)
        {
            DeviceSearch.Clear();
        }
        FilterDevices();
    }
    private void DeviceSearch_TextChanged(object sender, TextChangedEventArgs e) => FilterDevices();
    private void FilterDevices()
    {
        if (DevicePicker is null || DeviceSearch is null || TemplatePicker is null || CreateProjectButton is null)
        {
            return;
        }
        var query = DeviceSearch.Text.Trim();
        var pack = PackPicker.SelectedItem as InstalledPack;
        var devices = pack?.Manifest.Devices;
        var isPuya = string.Equals(pack?.Manifest.Vendor, "Puya", StringComparison.OrdinalIgnoreCase);
        var isStc = pack is not null && string.Equals(PackManufacturer(pack), "STC", StringComparison.OrdinalIgnoreCase);
        var searchHint = isStc ? "搜索型号，例如 IAP15F2K61S2；请以器件包中的完整型号为准。" : "搜索型号，例如 F103C8；封装和温度后缀可省略。";
        DeviceSearchHint.Text = searchHint;
        DeviceSearch.ToolTip = searchHint;
        DeviceSearch.IsEnabled = devices is not null;
        DevicePicker.ItemsSource = devices?.Where(d => query.Length == 0 ||
            d.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            query.StartsWith(d.Id, StringComparison.OrdinalIgnoreCase) ||
            isPuya && MatchesPuyaPackageAlias(d.Id, query)).ToArray();
        // 只过滤厂商目录，仍需明确选择实际型号，不从自由文本推断芯片。
        DevicePicker.SelectedIndex = -1;
        DevicePicker.IsEnabled = DevicePicker.Items.Count > 0;
        TemplatePicker.ItemsSource = null;
        TemplatePicker.IsEnabled = false;
        RefreshArduinoTemplateSelection();
        CreateProjectButton.IsEnabled = false;
        UpdateAg32LogicModeOption();
        ClearIdfVersionSelection();
        RefreshNewProjectAg32Configuration();
    }
    private static bool MatchesPuyaPackageAlias(string deviceId, string query)
    {
        // 普冉 DFP 的 x 可代表 K2/C1 等引脚变体；完整订货号仍按容量码匹配到 DFP 器件。
        var wildcard = deviceId.LastIndexOf('x');
        if (wildcard < 0 || wildcard == deviceId.Length - 1)
        {
            return false;
        }
        var normalized = query.Length > 0 && (query[0] == 'F' || query[0] == 'f') ? "PY32" + query : query;
        if (!normalized.StartsWith(deviceId[..wildcard], StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var remainder = normalized[wildcard..];
        if (remainder.Length <= 2)
        {
            return remainder.Length > 0 && char.IsLetter(remainder[0]);
        }
        var capacity = deviceId[(wildcard + 1)..];
        return Enumerable.Range(1, 2).Any(pinCodeLength =>
            remainder.Length >= pinCodeLength + capacity.Length &&
            remainder.AsSpan(pinCodeLength, capacity.Length).Equals(capacity.AsSpan(), StringComparison.OrdinalIgnoreCase));
    }
    private void DevicePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TemplatePicker is null || CreateProjectButton is null)
        {
            return;
        }
        var device = DevicePicker.SelectedItem as DeviceDefinition;
        UpdateMcuFavoriteControls();
        TemplatePicker.ItemsSource = device is null ? null : StudioX.Application.ZephyrTemplateCatalog.Templates(device);
        TemplatePicker.SelectedIndex = -1;
        TemplatePicker.IsEnabled = TemplatePicker.Items.Count > 0;
        CreateProjectButton.IsEnabled = false;
        RefreshArduinoTemplateSelection();
        RefreshDeviceDownloadHint();
        UpdateAg32LogicModeOption();
        ClearIdfVersionSelection();
        RefreshNewProjectAg32Configuration();
    }
    private void RefreshDeviceDownloadHint() => ShowDeviceDownloadHint((PackPicker?.SelectedItem as InstalledPack)?.Manifest.Id,
        DevicePicker?.SelectedItem as DeviceDefinition, TemplatePicker?.SelectedItem as ProjectTemplate);

    private void ShowDeviceDownloadHint(string? packId, DeviceDefinition? device, ProjectTemplate? template)
    {
        if (SelectedDeviceCapability is not null)
        {
            var text = "";
            if (packId is not null && device is { Architecture: "arm" or "riscv", Espressif: null } &&
                !StudioX.Application.Arduino.ArduinoTemplateCatalog.IsArduino(template))
            {
                try
                {
                    var config = OpenOcdService.ResolvePackConfiguration(packId, device);
                    text = StudioX.Application.ZephyrTemplateCatalog.IsZephyr(template)
                        ? "Zephyr 工程暂未接入板级下载与调试。"
                        : config is null
                        ? $"{device.Id} · 可编译，IDE 暂无下载配置。请使用厂商工具烧录。"
                        : config.RequiresBoardBinding
                        ? string.Join("、", config.OpenOcd.Probes.Select(p => p.DisplayName)) + " · 请在下载设置中按实物选择完整料号并绑定芯片。"
                        : "下载 · " + string.Join("、", config.OpenOcd.Probes.Select(p => p.DisplayName)) +
                            (StudioX.Engine.Debugging.DebugTargetProfile.Find(device) is null ? " · 暂无在线调试" : "");
                }
                catch (StudioXException error)
                {
                    text = $"{device.Id} · 下载配置不可用。{error.Message}";
                }
            }
            SelectedDeviceCapability.Text = text;
            SelectedDeviceCapability.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }
    private void UpdateAg32LogicModeOption()
    {
        if (Ag32LogicModePanel is null || Ag32LogicModeCheckBox is null)
        {
            return;
        }
        var show = PackPicker.SelectedItem is InstalledPack pack &&
            DevicePicker.SelectedItem is DeviceDefinition device && ProjectService.IsAg32LogicDevice(pack, device.Id);
        if (!show)
        {
            Ag32LogicModeCheckBox.IsChecked = false;
        }
        Ag32LogicModeCheckBox.IsEnabled = show;
        if (show && DevicePicker.SelectedItem is DeviceDefinition selectedDevice && Ag32DeviceCatalog.Find(selectedDevice.Id) is { } profile)
        {
            Ag32LogicDeviceHint.Text = $"{profile.DeviceId} · {profile.TargetDevice} / {profile.PackageName}";
            Ag32LogicModeDescription.Text = "联合构建 MCU 固件与 FPGA 位流；需配置 Supra 许可。";
        }
        Ag32LogicModePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }
    private async void TemplatePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateAg32LogicModeOption();
        if (CreateProjectButton is not null)
        {
            CreateProjectButton.IsEnabled = TemplatePicker.SelectedItem is ProjectTemplate;
        }
        RefreshArduinoTemplateSelection();
        RefreshDeviceDownloadHint();
        UpdateSelectedComponents();
        RefreshNewProjectAg32Configuration();
        await RefreshIdfVersionsAsync();
        RefreshNewProjectAg32Configuration();
    }
    private void ComponentSelection_Changed(object sender, RoutedEventArgs e) => UpdateSelectedComponents();
    private void UpdateSelectedComponents()
    {
        if (ProjectNameLabel is not null)
        {
            ProjectNameLabel.Text = "工程名称（支持中文）";
        }
        if (SelectedDevelopmentComponents is null)
        {
            return;
        }
        if (StudioX.Application.Arduino.ArduinoTemplateCatalog.IsArduino(TemplatePicker?.SelectedItem as ProjectTemplate))
        {
            var board = ArduinoBoardPicker?.SelectedItem as StudioX.Engine.Arduino.ArduinoBoard;
            SelectedDevelopmentComponents.Text = board is null ? "请选择 Arduino 开发板配置。" :
                "所需开发环境组件\n" + board.Platform.ToolsetId + " " + board.Platform.CoreVersion +
                "\n创建后可在“准备工程开发环境组件”安装此精确版本；ESP-IDF 与 Arduino 核心各自管理。";
            return;
        }
        if (StudioX.Application.ZephyrTemplateCatalog.IsZephyr(TemplatePicker?.SelectedItem as ProjectTemplate) &&
            DevicePicker.SelectedItem is DeviceDefinition zephyrDevice)
        {
            SelectedDevelopmentComponents.Text = StudioX.Application.ZephyrTemplateCatalog.Description(zephyrDevice) +
                $"\n所需组件：{ZephyrDeviceCatalog.ToolsetId} {ZephyrDeviceCatalog.ToolsetVersion}";
            return;
        }
        SelectedDevelopmentComponents.Text = PackPicker?.SelectedItem is InstalledPack pack &&
            DevicePicker?.SelectedItem is DeviceDefinition device && TemplatePicker?.SelectedItem is ProjectTemplate template
            ? ProjectComponentSummary.ForSelection(pack, device.Id, template.Id, Ag32LogicModeCheckBox?.IsChecked == true) : "";
    }
    private async void CreateProject_Click(object sender, RoutedEventArgs e)
    {
        if (projectDirectory is not null)
        {
            await ShowProjectDetailsAsync();
            return;
        }
        if (PackPicker.SelectedItem is not InstalledPack pack || DevicePicker.SelectedItem is not DeviceDefinition device || TemplatePicker.SelectedItem is not ProjectTemplate template)
        {
            Status.Text = "请先明确选择器件厂商、芯片包、器件型号和模板。";
            return;
        }
        var configuration = newProjectAg32Configuration?.File;
        if (configuration is not null && !MatchesNewProjectAg32Device(pack, device))
        {
            Status.Text = "当前器件与 AG32 配置文件不匹配。";
            return;
        }
        var enableAg32Logic = Ag32LogicModeCheckBox.IsChecked == true;
        var name = ProjectName.Text;
        try
        {
            StudioX.Engine.ProjectName.Validate(name);
        }
        catch (StudioX.Foundation.StudioXException error)
        {
            Status.Text = error.Message;
            ProjectName.Focus();
            return;
        }
        var isArduino = StudioX.Application.Arduino.ArduinoTemplateCatalog.IsArduino(template);
        var isZephyr = StudioX.Application.ZephyrTemplateCatalog.IsZephyr(template);
        var arduinoBoard = ArduinoBoardPicker.SelectedItem as StudioX.Engine.Arduino.ArduinoBoard;
        if (isArduino && arduinoBoard is null)
        {
            Status.Text = "请选择与芯片匹配的 Arduino 开发板配置。";
            return;
        }
        var idfSelection = IdfVersionPicker.SelectedItem as StudioX.Application.Tools.EspressifProjectVersionChoice;
        if (!isArduino && !isZephyr && device.Espressif?.Framework == "esp-idf" &&
            (idfSelection?.CanCreate != true || !idfSelection.Matches(pack, device.Id, template.Id)))
        {
            Status.Text = "请选择可创建的 ESP-IDF 开发环境组件版本。";
            return;
        }
        var dialog = new OpenFolderDialog { Title = "选择新工程的父目录" };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        await RunAsync(async token =>
        {
            if (!isArduino && !isZephyr && idfSelection is not null)
            {
                await services.EspressifProjectVersions.EnsureSelectionAsync(idfSelection, token);
            }
            var destination = Path.Combine(dialog.FolderName, name);
            ProjectManifest created;
            if (configuration is not null)
            {
                Status.Text = "正在创建工程并生成 AG32 外设初始化代码…";
                created = await services.Projects.CreateFromAg32ConfigurationAsync(pack, template.Id, name, destination,
                    configuration, services.Toolsets, token, enableAg32Logic);
                ClearNewProjectAg32Configuration();
            }
            else
            {
                created = isArduino
                    ? await services.Arduino.CreateFromPackAsync(pack, device.Id, arduinoBoard!.Id, name, destination, token)
                    : isZephyr ? await services.ZephyrProjects.CreateFromPackAsync(pack, device.Id, name, destination, token)
                        : await services.Projects.CreateAsync(pack, device.Id, template.Id, name, destination, token, enableAg32Logic);
            }
            Log("工程已创建，Git 仓库已初始化（main 分支）；请在工程终端设置身份并提交。");
            await OpenProjectAsync(destination, token);
            if (configuration is not null)
            {
                Status.Text = "工程已创建，AG32 外设初始化代码已生成。";
            }
            else if (created.Logic is { } logic)
            {
                await OpenSourceAsync(logic.VerilogFile, token);
            }
        });
    }
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!SourceEditor.IsKeyboardFocusWithin && Ag32InterconnectTab.IsSelected && InterconnectDocument is { } editor)
        {
            await editor.ApplyDraftAsync();
            return;
        }
        if (!SourceEditor.IsKeyboardFocusWithin && Ag32ImportTab.IsSelected)
        {
            Status.Text = "请确认导入预览后选择“应用并生成”。";
            return;
        }
        await RunAsync(SaveCurrentSourceAsync);
    }

    private async Task SaveCurrentSourceAsync(CancellationToken token)
    {
        if (activeEditor is not { } session)
        {
            Status.Text = "没有需要保存的文件。";
            return;
        }
        var directory = RequireProject();
        await SaveEditorAsync(directory, session, token);
        guideSaved = !session.IsDirty;
        RefreshFirstProjectGuide();
        Status.Text = "已保存 " + session.Source.RelativePath;
    }
    private async void VerifyTools_Click(object sender, RoutedEventArgs e) => await VerifyProjectComponentsAsync();
    private Task VerifyProjectComponentsAsync() => RunAsync(async token =>
    {
        var directory = RequireProject();
        // 显式校验优先于自动摘要，切页产生的迟到摘要不能覆盖校验结果。
        checkingProjectTools = true;
        inventoryRead?.Cancel();
        try
        {
            ShowDocument(ExtensionsTab);
            ToolInventory.Text = "正在校验当前工程需要的开发环境组件…";
            ToolInventory.Text = await services.ToolInventory.VerifyProjectAsync(directory, new Progress<string>(message => Status.Text = message), token);
            Status.Text = "当前工程的开发环境组件校验完成。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ToolInventory.Text = "已取消开发环境组件校验。";
            throw;
        }
        catch (Exception error)
        {
            ToolInventory.Text = "开发环境组件校验失败：" + error.Message;
            throw;
        }
        finally
        {
            checkingProjectTools = false;
        }
    });
    private string RequireProject() => projectDirectory ?? throw new StudioXException("PROJECT_REQUIRED", "请先创建或打开工程。");
    private async void Build_Click(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        EnsureNoActiveDebug();
        var directory = RequireProject();
        await SaveAllSourcesAsync(directory, token);
        ShowBottom(0);
        BuildLog.Clear();
        guideBuild = null;
        RefreshFirstProjectGuide();
        var report = await BuildWithSummaryAsync(directory, token);
        guideBuild = report;
        RefreshFirstProjectGuide();
        if (report.Success && (await ProjectService.ReadAsync(directory, token)).Kind is ProjectKind.CubeMx or ProjectKind.Vendor)
        {
            await RefreshExplorerLanguageAsync(token);
        }
        if (report.LogPath is { } logPath)
        {
            Log("构建日志：" + logPath);
        }
        foreach (var artifact in report.Artifacts)
        {
            Log(artifact);
        }
        Log(report.Summary);
        Status.Text = report.Summary;
    });
    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (GitGraph.IsMutating)
        {
            Status.Text = "请等待 Git 操作完成。";
            return;
        }
        operationCancellation?.Cancel();
        buildMemoryCancellation?.Cancel();
        if (IsMicroPythonProject)
        {
            try
            {
                await MicroPythonPanel.StopAsync();
            }
            catch (Exception ex)
            {
                Log(ex.ToString());
                Status.Text = ex.Message;
            }
        }
    }

    private async void Decode_Click(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (PluginPicker.SelectedItem is not string manifest)
        {
            throw new StudioXException("PLUGIN_REQUIRED", "请先选择解码插件。");
        }
        var result = await services.Plugins.DecodeAsync(manifest, Encoding.UTF8.GetBytes(PluginInput.Text), token);
        PluginOutput.Text = JsonSerializer.Serialize(result, JsonStore.Options);
    });

    private Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (!pendingOperation.IsCompleted || closing)
        {
            Status.Text = "请等待当前操作完成。";
            return Task.CompletedTask;
        }
        pendingOperation = RunCoreAsync(action);
        return pendingOperation;
    }
    private async Task RunCoreAsync(Func<CancellationToken, Task> action)
    {
        operationCancellation = new CancellationTokenSource();
        UpdateProjectActions(busy: true);
        CancelButton.IsEnabled = true;
        try
        {
            await action(operationCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            Status.Text = "操作已取消";
            Log(Status.Text);
        }
        catch (Exception ex)
        {
            Status.Text = ex is StudioXException studio ? studio.Code + "：" + studio.Message : ex.Message;
            Log(ex.ToString());
            ShowTroubleshooting(FailureDiagnostic(ex));
        }
        finally
        {
            operationCancellation.Dispose();
            operationCancellation = null;
            UpdateProjectActions(busy: false);
        }
    }
    private void Log(string text)
    {
        var follow = BuildLog.FollowingTail;
        BuildLog.AppendLogLine($"[{DateTime.Now:HH:mm:ss}] {text}");
        if (BuildLog.Document.TextLength > 500000)
        {
            BuildLog.Document.Replace(0, BuildLog.Document.TextLength - 400000, "[较早日志已截断；完整日志保存在构建日志文件中]\n");
        }
        if (follow)
        {
            BuildLog.ScrollToEnd();
        }
    }
    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel)
        {
            if (ideRestartOnExit)
            {
                CancelIdeRestart();
            }
            return;
        }
        if (closed)
        {
            return;
        }
        e.Cancel = true;
        if (closing)
        {
            return;
        }
        var restartAfterClose = ideRestartRequested;
        ideRestartRequested = false;
        closing = true;
        ideUpdateCancellation?.Cancel();
        // 图形配置草稿属于插件会话；用户取消关闭前不能先取消其宿主。
        if (!await ConfirmAg32DraftAsync("退出 IDE") || !await ConfirmPluginConfigurationDraftsAsync(null))
        {
            if (restartAfterClose)
            {
                CancelIdeRestart();
            }
            closing = false;
            return;
        }
        projectSyncCancellation?.Cancel();
        IsEnabled = false;
        packSyncCancellation?.Cancel();
        bundledPackCancellation?.Cancel();
        aiCancellation?.Cancel();
        pluginWorkspaceCancellation?.Cancel();
        pluginInvocationCancellation?.Cancel();
        CancelOutline();
        CancelFreeRtosRead();
        CancelProjectTreeLoading();
        workspaceSearchCancellation?.Cancel();
        CancelBuildMemoryRefresh();
        CloseCodeAssistance();
        if (!GitGraph.IsMutating)
        {
            operationCancellation?.Cancel();
        }
        var documentAccepted = false;
        try
        {
            await ideUpdateTask;
            await pendingOperation;
            await workspaceSearchTask;
            await StopProjectSynchronizationAsync();
            await buildMemoryRefreshTask;
            await StopPackSyncAsync();
            await StopBundledPackCheckAsync();
            await pendingZoomSave;
            try
            {
                await agentAccessSaveTask;
            }
            catch (Exception ex)
            {
                Log("保存 Agent 授权模式：" + ex);
            }
            breakpointSaveTimer.Stop();
            await PersistBreakpointLinesAsync();
            await services.Debugger.StopAsync();
            await debugNavigationTask;
            await debugRtosTask;
            await assistTask;
            await outlineTask;
            await Task.WhenAll(hoverTask, navigationTask);
            await StopLiveDiagnosticsAsync();
            if (!await ConfirmDocumentsAsync(retainEditorDrafts: editorPersistenceEnabled))
            {
                if (restartAfterClose)
                {
                    CancelIdeRestart();
                }
                closing = false;
                IsEnabled = true;
                if (projectDirectory is { } directory)
                {
                    StartProjectSynchronization(directory);
                    projectChangeSession?.RequestRescan();
                }
                QueueOutlineRefresh();
                QueueLiveDiagnostics();
                await ReloadPluginWorkspaceAsync(CancellationToken.None);
                return;
            }
            await editorCheckpointTask;
            if (editorPersistenceEnabled)
            {
                await services.WorkbenchLayout.SaveAsync(CaptureWorkbenchLayout());
            }
            await PersistEditorCheckpointAsync();
            editorCheckpointTimer.Stop();
            diagnosticPoll.Stop();
            CancelFind();
            documentAccepted = true;
            inventoryRead?.Cancel();
            ClearAg32Documents();
            pluginUiTimer.Stop();
            services.PluginManager.Changed -= PluginCatalog_Changed;
            await StopPluginWorkspaceAsync();
            await StopApplicationPluginsAsync();
            await PluginManager.ShutdownAsync();
            await DisposeAiMcpSessionAsync();
            await SerialView.ShutdownAsync();
            await MicroPythonPanel.StopAsync();
            await SerialPlotView.ShutdownAsync();
            await OpenOcdPlotPanel.CloseSessionAsync();
            await ProjectTerminal.ShutdownAsync();
            BackgroundVideo.Close();
            await StopSimulationAsync();
            await services.DisposeAsync();
            ideRestartOnExit = restartAfterClose;
        }
        catch (Exception ex)
        {
            Log("关闭清理：" + ex);
            if (restartAfterClose)
            {
                CancelIdeRestart();
                if (documentAccepted)
                {
                    MessageBox.Show(this, $"退出清理失败，未启动更新。请重新打开 MCU StudioX 后再试。\n\n{ex.Message}",
                        "IDE 更新", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            if (!documentAccepted)
            {
                closing = false;
                IsEnabled = true;
                QueueOutlineRefresh();
                QueueLiveDiagnostics();
                Status.Text = "未能保存修改，窗口保持打开。";
                if (projectDirectory is { } directory && projectChangeSession is null)
                {
                    StartProjectSynchronization(directory);
                    projectChangeSession?.RequestRescan();
                }
                await ReloadPluginWorkspaceAsync(CancellationToken.None);
            }
        }
        finally
        {
            if (closing)
            {
                closed = true;
                _ = Dispatcher.BeginInvoke(new Action(Close));
            }
        }
    }
}
