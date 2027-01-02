namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Application.Tools;
using StudioX.Packages;

public partial class MainWindow
{
    private int idfSelectionRevision;
    private bool applyingIdfSelection;
    private EspressifProjectVersionChoice? requestedIdfVersion;

    private void ClearIdfVersionSelection()
    {
        if (IdfVersionPanel is null || applyingIdfSelection)
        {
            return;
        }
        idfSelectionRevision++;
        IdfVersionPanel.Visibility = Visibility.Collapsed;
        IdfVersionPicker.ItemsSource = null;
    }
    private async Task RefreshIdfVersionsAsync()
    {
        if (IdfVersionPanel is null || applyingIdfSelection)
        {
            return;
        }
        var revision = ++idfSelectionRevision;
        if (PackPicker.SelectedItem is not InstalledPack pack || DevicePicker.SelectedItem is not DeviceDefinition device ||
            TemplatePicker.SelectedItem is not ProjectTemplate template || device.Espressif?.Framework != "esp-idf" ||
            StudioX.Application.Arduino.ArduinoTemplateCatalog.IsArduino(template) || StudioX.Application.ZephyrTemplateCatalog.IsZephyr(template))
        {
            ClearIdfVersionSelection();
            return;
        }
        IdfVersionPanel.Visibility = Visibility.Visible;
        IdfVersionPicker.IsEnabled = false;
        CreateProjectButton.IsEnabled = false;
        IdfVersionDescription.Text = "正在读取已安装的匹配版本…";
        try
        {
            var choices = await services.EspressifProjectVersions.ListAsync(pack, device.Id, template.Id);
            if (revision != idfSelectionRevision)
            {
                return;
            }
            applyingIdfSelection = true;
            try
            {
                var selected = EspressifProjectVersionChoice.ChooseInitial(choices, pack, device.Id, template.Id, requestedIdfVersion);
                IdfVersionPicker.ItemsSource = choices;
                IdfVersionPicker.SelectedItem = selected;
                UpdateIdfSelection(selected);
            }
            finally
            {
                applyingIdfSelection = false;
            }
        }
        catch (Exception error)
        {
            if (revision != idfSelectionRevision)
            {
                return;
            }
            IdfVersionPicker.ItemsSource = null;
            IdfVersionDescription.Text = "读取版本失败：" + error.Message;
            CreateProjectButton.IsEnabled = false;
            Log(FailureDiagnostic(error));
        }
        finally
        {
            if (revision == idfSelectionRevision)
            {
                IdfVersionPicker.IsEnabled = true;
            }
        }
    }
    private void IdfVersionPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (applyingIdfSelection || IdfVersionDescription is null ||
            IdfVersionPicker.SelectedItem is not EspressifProjectVersionChoice selected)
        {
            return;
        }
        requestedIdfVersion = selected;
        applyingIdfSelection = true;
        try
        {
            UpdateIdfSelection(selected);
        }
        finally
        {
            applyingIdfSelection = false;
        }
    }

    private void UpdateIdfSelection(EspressifProjectVersionChoice? selected)
    {
        if (selected?.Pack is { } pack)
        {
            // 自动选择也需要切换实际器件包，否则界面上的 SDK 与写入工程的锁定版本会不同。
            if (!installedPacks.Any(p => selected.Matches(p, selected.DeviceId, selected.TemplateId)))
            {
                IdfVersionDescription.Text = "器件包目录已变化，请刷新后重新选择 ESP-IDF 版本。";
                CreateProjectButton.IsEnabled = false;
                return;
            }
            if (PackPicker.SelectedItem is not InstalledPack current || !selected.Matches(current, selected.DeviceId, selected.TemplateId))
            {
                SelectPack(pack);
                DevicePicker.SelectedItem = DevicePicker.Items.Cast<DeviceDefinition>().Single(item => item.Id == selected.DeviceId);
                TemplatePicker.SelectedItem = TemplatePicker.Items.Cast<ProjectTemplate>().Single(item => item.Id == selected.TemplateId);
                UpdateSelectedComponents();
            }
        }
        IdfVersionDescription.Text = selected?.Message ?? (requestedIdfVersion is { } requested &&
            DevicePicker.SelectedItem is DeviceDefinition device && requested.DeviceId == device.Id
            ? $"原选的 ESP-IDF {requested.SdkVersion} 不再匹配当前模板，请重新选择。"
            : "没有已就绪的 ESP-IDF 版本。请先准备组件，或手动选择未安装的版本，创建后再准备对应组件。");
        CreateProjectButton.IsEnabled = selected?.CanCreate == true;
    }
}
