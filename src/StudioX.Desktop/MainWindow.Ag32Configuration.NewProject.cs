namespace StudioX.Desktop;

using System.Windows;
using Microsoft.Win32;
using StudioX.Engine;
using StudioX.Packages;

public partial class MainWindow
{
    private (Ag32ConfigurationFile File, string FileName)? newProjectAg32Configuration;

    private async void SelectNewProjectAg32Configuration_Click(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        var dialog = new OpenFileDialog { Title = "选择用于新建工程的 AG32 外设配置", Filter = Ag32ConfigurationFilter };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        await LoadNewProjectAg32ConfigurationAsync(dialog.FileName, token);
        if (TemplatePicker.IsEnabled)
        {
            TemplatePicker.Focus();
        }
    });

    private async Task LoadNewProjectAg32ConfigurationAsync(string path, CancellationToken token)
    {
        var configuration = await Ag32ConfigurationFile.ReadAsync(path, token);
        _ = configuration.RequireDeviceProfile();
        newProjectAg32Configuration = (configuration, Path.GetFileName(path));
        SelectNewProjectAg32Device();
        TemplatePicker.SelectedIndex = -1;
    }

    private bool MatchesNewProjectAg32Device(InstalledPack? pack, DeviceDefinition? device) =>
        newProjectAg32Configuration is { } selected && pack is not null && device?.Id == selected.File.DeviceId &&
        ProjectService.IsAg32LogicDevice(pack, device.Id);

    private void SelectNewProjectAg32Device()
    {
        if (newProjectAg32Configuration is not { } selected)
        {
            return;
        }
        if (!MatchesNewProjectAg32Device(PackPicker.SelectedItem as InstalledPack, DevicePicker.SelectedItem as DeviceDefinition))
        {
            var pack = installedPacks.Where(pack => ProjectService.IsAg32LogicDevice(pack, selected.File.DeviceId))
                .OrderByDescending(pack => pack.Manifest.Version, Comparer<string>.Create(PackVersion.Compare)).FirstOrDefault();
            SelectPack(pack);
            DeviceSearch.Clear();
            DevicePicker.SelectedItem = DevicePicker.Items.Cast<DeviceDefinition>().SingleOrDefault(device => device.Id == selected.File.DeviceId);
        }
        RefreshNewProjectAg32Configuration();
    }

    private void RefreshNewProjectAg32Configuration()
    {
        if (NewProjectAg32ConfigurationPanel is null)
        {
            return;
        }

        ChooseNewProjectAg32ConfigurationButton.IsEnabled = RemoveNewProjectAg32ConfigurationButton.IsEnabled = !projectActionsBusy;
        NewProjectAg32ConfigurationPanel.Visibility = newProjectAg32Configuration.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (newProjectAg32Configuration is not { } selected)
        {
            return;
        }

        NewProjectAg32ConfigurationName.Text = selected.FileName;
        var ready = MatchesNewProjectAg32Device(PackPicker.SelectedItem as InstalledPack, DevicePicker.SelectedItem as DeviceDefinition);
        var hint = ready
            ? (TemplatePicker.SelectedItem is ProjectTemplate ? "创建时生成外设初始化代码。" : "请选择工程模板，创建时会生成外设初始化代码。")
            : installedPacks.Any(pack => ProjectService.IsAg32LogicDevice(pack, selected.File.DeviceId))
                ? "当前选择与配置文件不匹配。请选择文件指定的器件，或移除配置。"
                : "尚未安装匹配的器件包。导入对应 .mcupack 后会自动选择该器件。";
        if (ready && selected.File.VerilogBindings.Length > 0)

        {
            hint += "\n新工程采用模板的 Verilog 配置。";
        }

        NewProjectAg32ConfigurationHint.Text = $"{selected.File.DeviceId} · {selected.File.Package}\n{hint}";
        NewProjectAg32ConfigurationHint.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            ready ? "Muted" : "DiagnosticWarning");
        if (!ready)
        {
            CreateProjectButton.IsEnabled = false;
        }
    }

    private void ClearNewProjectAg32Configuration()
    {
        newProjectAg32Configuration = null;
        RefreshNewProjectAg32Configuration();
    }

    private async void RemoveNewProjectAg32Configuration_Click(object sender, RoutedEventArgs e)
    {
        ClearNewProjectAg32Configuration();
        CreateProjectButton.IsEnabled = TemplatePicker.SelectedItem is ProjectTemplate;
        RefreshArduinoTemplateSelection();
        await RefreshIdfVersionsAsync();
    }
}
