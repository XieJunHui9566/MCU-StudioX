namespace StudioX.Desktop;

using System.Windows;
using StudioX.Engine;

public partial class CubeMxImportWindow : Window
{
    private bool hasPresets;
    public CubeMxImportWindow(CubeMxInspection inspection, ProjectManifest? previous = null)
    {
        InitializeComponent();
        ProjectInfo.Text = inspection.Name + "  /  " + inspection.Device;
        ProjectPath.Text = inspection.Directory;
        if (previous?.CubeMx is { } recorded)
        {
            Heading.Text = Title = "更新 CubeMX 工程配置";
            ApplyButton.Content = "更新并打开";
            ProjectInfo.Text = $"已记录  {previous.Name} / {previous.DeviceId} / {recorded.ConfigurePreset ?? recorded.BuildType}\n当前    {inspection.Name} / {inspection.Device} / {inspection.IocFile}";
        }
        TargetInfo.Text = CubeMxIdentity.DescribeTarget(inspection.Device);
        RegenerationInfo.Text = (inspection.KeepUserCode switch
        {
            true => "CubeMX 已启用保留用户代码。",
            false => "注意，CubeMX 已关闭保留用户代码，重新生成可能丢失已写代码。",
            null => "请先核对 CubeMX 是否开启保留用户代码。"
        }) + "重新生成前请备份工程。主循环代码应放在 USER CODE BEGIN 3 之后、循环右花括号之前。";
        if (inspection.PresetsPending)
        {
            ApplyButton.IsEnabled = Configuration.IsEnabled = false;
            ConfigurationLabel.Text = "正在校验 ARM 工具链并读取 CMake 预设…";
        }
        else
        {
            SetPresets(inspection, previous);
        }
    }

    internal async Task<CubeMxInspection> LoadPresetsAsync(CubeMxInspection initial, ProjectManifest? previous,
        CubeMxImportService service, CancellationToken token)
    {
        try
        {
            var progress = new Progress<string>(message =>
            {
                if (IsVisible && !Configuration.IsEnabled)
                {
                    ConfigurationLabel.Text = message;
                }
            });
            var resolved = await service.InspectAsync(initial.Directory, token, progress);
            token.ThrowIfCancellationRequested();
            if (!IsVisible)
            {
                return initial;
            }
            if (initial.Device != resolved.Device || initial.Name != resolved.Name || initial.IocFile != resolved.IocFile ||
                initial.KeepUserCode != resolved.KeepUserCode)

            {
                throw new StudioX.Foundation.StudioXException("CUBEMX_CHANGED", "读取预设时 .ioc 信息已变化，请重新打开工程。");
            }
            SetPresets(resolved, previous);
            return resolved;
        }
        catch
        {
            // 退出模态消息循环后由打开工程操作统一记录原始异常。
            if (IsVisible)
            {
                Close();
            }
            throw;
        }
    }

    private void SetPresets(CubeMxInspection inspection, ProjectManifest? previous)
    {
        ConfigurationLabel.Text = "构建配置";
        hasPresets = inspection.ConfigurePresets.Count > 0;
        Configuration.ItemsSource = hasPresets ? inspection.ConfigurePresets : new[] { "Debug", "Release", "RelWithDebInfo", "MinSizeRel" };
        var preferred = hasPresets ? previous?.CubeMx?.ConfigurePreset : previous?.CubeMx?.BuildType;
        Configuration.SelectedItem = Configuration.Items.Cast<string>().FirstOrDefault(name => name == preferred)
            ?? Configuration.Items.Cast<string>().FirstOrDefault(name => name.Equals("Debug", StringComparison.OrdinalIgnoreCase)) ?? Configuration.Items[0];
        Configuration.IsEnabled = ApplyButton.IsEnabled = true;
    }
    public string? ConfigurePreset => hasPresets ? (string)Configuration.SelectedItem : null;
    public string BuildType => hasPresets ? "Debug" : (string)Configuration.SelectedItem;
    private void Import_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
