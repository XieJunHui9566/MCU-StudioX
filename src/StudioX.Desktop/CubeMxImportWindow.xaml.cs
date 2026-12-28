namespace StudioX.Desktop;

using System.Windows;
using StudioX.Engine;

public partial class CubeMxImportWindow : Window
{
    private readonly bool hasPresets;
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
        hasPresets = inspection.ConfigurePresets.Count > 0;
        Configuration.ItemsSource = hasPresets ? inspection.ConfigurePresets : new[] { "Debug", "Release", "RelWithDebInfo", "MinSizeRel" };
        var preferred = hasPresets ? previous?.CubeMx?.ConfigurePreset : previous?.CubeMx?.BuildType;
        Configuration.SelectedItem = Configuration.Items.Cast<string>().FirstOrDefault(name => name == preferred)
            ?? Configuration.Items.Cast<string>().FirstOrDefault(name => name.Equals("Debug", StringComparison.OrdinalIgnoreCase)) ?? Configuration.Items[0];
    }
    public string? ConfigurePreset => hasPresets ? (string)Configuration.SelectedItem : null;
    public string BuildType => hasPresets ? "Debug" : (string)Configuration.SelectedItem;
    private void Import_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
