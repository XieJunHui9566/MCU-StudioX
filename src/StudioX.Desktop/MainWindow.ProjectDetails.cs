namespace StudioX.Desktop;

using System.Windows;
using StudioX.Application;
using StudioX.Engine;

public partial class MainWindow
{
    private ProjectManifest? currentProjectManifest
    {
        get;
        set
        {
            // 重新加载模板时可能仍是同一份编辑缓冲区，旧型号的建议不能继续接受。
            if (!ReferenceEquals(field, value))
            {
                CancelInlineCompletion();
            }
            field = value;
        }
    }
    private int projectDetailsRevision;

    private async void DevicesAndTemplates_Click(object sender, RoutedEventArgs e)
    {
        if (projectDirectory is null)
        {
            await RunAsync(token => BeginNewProjectAsync(token));
        }
        else
        {
            if (IsStcProject && (loadedBuildSettings is not null || loadedMx251Settings is not null) && ProjectDetailsPanel.DataContext is not null)
            {
                PackagesTab.Visibility = Visibility.Visible;
                NewProjectPanel.Visibility = Visibility.Collapsed;
                ProjectDetailsPanel.Visibility = Visibility.Visible;
                ShowDocument(PackagesTab);
            }
            else
            {
                await RunAsync(_ => ShowProjectDetailsAsync());
            }
        }
    }

    private void SetProjectDetailsMode(ProjectManifest? project)
    {
        currentProjectManifest = project;
        HeaderDevice.Text = project?.DeviceId ?? "";
        var editor = ProjectConfigurationLauncher.For(project);
        var ioc = ProjectConfigurationLauncher.IocFile(project);
        var configuration = ioc ?? project?.Vendor?.ConfigurationFile;
        OpenConfigurationButton.Visibility = editor is null ? Visibility.Collapsed : Visibility.Visible;
        SetGraphicalProject(project);
        ConfigurationCaption.Text = editor?.Caption ?? "";
        OpenConfigurationButton.ToolTip = editor is null ? null : !editor.OpensFile
            ? $"启动 {editor.DisplayName}。在工作区打开 {configuration}，尚未导入时选择「导入已有工程」。"
            : $"用 {editor.DisplayName} 打开 {configuration}。" + (ioc is not null
                ? "重新生成时请启用 Keep User Code。" : "重新生成前请备份并核对用户代码保留区。");
        System.Windows.Automation.AutomationProperties.SetName(OpenConfigurationButton,
            editor is null ? "" : $"打开 {editor.DisplayName} · {configuration}");
        FitToolbar();
        BuildAssemblyMenu.IsEnabled = BuildAssemblyButton.IsEnabled = BuildAssemblyService.Supports(project);
        InvalidateBuildAssembly("成功编译后显示当前固件对应的汇编。");
        ShowBuildAssembly(false);
        projectDetailsRevision++;
        ZephyrDeviceTreeButton.Visibility = project?.Kind == ProjectKind.Zephyr ? Visibility.Visible : Visibility.Collapsed;
        ZephyrDeviceTreeButton.IsEnabled = false;
        NewProjectPanel.Visibility = project is null ? Visibility.Visible : Visibility.Collapsed;
        NewProjectPanel.IsEnabled = project is null;
        ProjectDetailsPanel.Visibility = project is null ? Visibility.Collapsed : Visibility.Visible;
        ProjectDetailsPanel.DataContext = null;
        BuildSettingsCard.Visibility = project?.Kind is ProjectKind.Arduino or ProjectKind.Zephyr or ProjectKind.MicroPython or ProjectKind.Pic ? Visibility.Collapsed : Visibility.Visible;
        loadedBuildSettings = null;
        loadedMx251Settings = null;
        stcCodeRomLimit = null;
        stcRamLimits = null;
        ConfigureBuildSettingsForProject();
        UpdateBuildSettingsControls();
        ConfigureEspressifModuleForProject();
        ConfigureStcIspForProject();
        ConfigureMx251IspForProject();
        RefreshAg32LogicUi(project);
    }

    private async Task ShowProjectDetailsAsync()
    {
        if (projectDirectory is not { } directory || currentProjectManifest is not { } project)
        {
            return;
        }
        var revision = ++projectDetailsRevision;
        NewProjectPanel.Visibility = Visibility.Collapsed;
        NewProjectPanel.IsEnabled = false;
        ProjectDetailsPanel.Visibility = Visibility.Visible;
        CurrentProjectName.Text = project.Name;
        CurrentProjectDeviceId.Text = project.Kind == ProjectKind.Zephyr && project.Zephyr?.FormatVersion != 2
            ? project.Zephyr!.BoardTarget : project.DeviceId;
        CurrentProjectTemplateId.Text = project.Kind == ProjectKind.CubeMx ? "CubeMX 导入" :
            project.Vendor?.TargetName ?? project.Vendor?.Generator ?? project.TemplateId;
        CurrentProjectDescriptionHeading.Text = project.Kind switch
        {
            ProjectKind.CubeMx or ProjectKind.Vendor => "工程来源说明",
            ProjectKind.Zephyr => "Zephyr 自定义板级配置（创建时）",
            _ => "模板默认配置（创建时）"
        };
        TemplateDefaultsNote.Visibility = project.Kind is ProjectKind.Arduino or ProjectKind.CubeMx or ProjectKind.Vendor or ProjectKind.Zephyr or ProjectKind.MicroPython
            ? Visibility.Collapsed : Visibility.Visible;
        CurrentProjectPackVersion.Text = project.Kind is ProjectKind.CubeMx or ProjectKind.Vendor ? "不适用" : project.PackVersion;
        CurrentProjectToolset.Text = project.Kind == ProjectKind.Zephyr
            ? $"Zephyr {project.Zephyr!.ZephyrVersion} · {project.ToolsetId} {project.ToolsetVersion} · {project.Zephyr.BoardTarget}"
            : $"{project.ToolsetId} {project.ToolsetVersion} · {project.CompilerId}";
        ApplyProjectDetails(ProjectDeviceInfo.Recorded(project));
        loadedBuildSettings = null;
        loadedMx251Settings = null;
        stcCodeRomLimit = null;
        stcRamLimits = null;
        BuildSettingsStatus.Text = project.Kind == ProjectKind.Zephyr
            ? "Zephyr 使用 prj.conf、Devicetree 和 CMakeLists.txt 配置编译。"
            : "正在读取编译参数…";
        UpdateBuildSettingsControls();
        ConfigureEspressifModuleForProject();
        ShowDocument(PackagesTab);
        var details = await ProjectDeviceInfo.ReadAsync(directory, project);
        if (project.Kind is ProjectKind.Arduino or ProjectKind.Pic)
        {
            ApplyProjectDetails(details);
            return;
        }
        if (project.Kind == ProjectKind.MicroPython)
        {
            CurrentProjectToolset.Text = $"MicroPython {project.MicroPython!.Version} · {project.MicroPython.Board}";
            BuildSettingsStatus.Text = "MicroPython 脚本不使用 GCC 编译参数；请通过 MicroPython 页面上传。";
            if (revision == projectDetailsRevision && projectDirectory == directory && !closing)
            {
                ApplyProjectDetails(details);
            }
            return;
        }
        if (project.Kind == ProjectKind.Zephyr)
        {
            if (revision == projectDetailsRevision && projectDirectory == directory && !closing)
            {
                ApplyProjectDetails(details);
            }
            return;
        }
        if (IsMx251Project)
        {
            var mxSettings = await services.Mx251Settings.ReadAsync(directory);
            if (revision == projectDetailsRevision && projectDirectory == directory && !closing)
            {
                ApplyProjectDetails(details);
                ApplyMx251Settings(mxSettings);
                if (ProjectCapabilities.For(project).Download)
                {
                    await LoadMx251IspAsync(directory, revision);
                }
            }
            return;
        }
        var settings = await services.Builds.LoadSettingsAsync(directory);
        var romLimit = await services.Builds.ReadStcCodeRomLimitAsync(directory);
        var ramLimits = await ReadStcRamLimitsForUiAsync(directory);
        // 工程切换、关闭或窗口关闭期间完成的旧读取不能覆盖新页面。
        if (revision == projectDetailsRevision && projectDirectory == directory && !closing)
        {
            stcCodeRomLimit = romLimit;
            stcRamLimits = ramLimits;
            ApplyProjectDetails(details);
            ApplyBuildSettings(settings);
            if (IsEspressifProject)
            {
                await LoadEspressifModuleAsync(directory, revision);
            }
            if (IsStcSdccProject)
            {
                await LoadStcIspProjectAsync(directory, revision);
            }
        }
    }

    private void ApplyProjectDetails(ProjectDeviceInfo details)
    {
        ProjectDetailsPanel.DataContext = details;
        var manufacturer = ManufacturerOption.FromId(details.Manufacturer);
        CurrentProjectVendor.Text = manufacturer.Description;
        CurrentProjectVendorLogo.Source = manufacturer.Logo;
        CurrentProjectVendorLogoFrame.Width = Math.Max(56, manufacturer.LogoFrameWidth);
        CurrentProjectVendorMonogram.Text = manufacturer.Monogram;
        CurrentProjectVendorMonogram.Visibility = manufacturer.Logo is null ? Visibility.Visible : Visibility.Collapsed;
        CurrentProjectVendorLogoFrame.Visibility = Visibility.Visible;
    }
}
