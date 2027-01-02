namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;

public partial class MainWindow
{
    private TabItem? helpTab;
    private HelpCenterView? helpCenter;
    private Task ShowHelpAsync(string id = "quick-start")
    {
        if (helpTab is null || !WorkspaceTabs.Items.Contains(helpTab))
        {
            helpCenter = new HelpCenterView(services.Help);
            helpTab = AddToolTab("帮助中心", helpCenter);
        }
        helpCenter!.Open(id);
        ShowDocument(helpTab);
        return Task.CompletedTask;
    }
    private Task ShowContextHelpAsync() => ShowHelpAsync(GitGraphTab.IsSelected ? (GitSnapshotsHost.IsVisible ? "graphical-project" : "git-terminal") : Ag32InterconnectTab.IsSelected ? "ag32-soft-ip" : "quick-start");
    private async void QuickStart_Click(object sender, RoutedEventArgs e) => await ShowHelpAsync();
    private async void Ag32IpHelp_Click(object sender, RoutedEventArgs e) => await ShowHelpAsync("ag32-soft-ip");
    private async void PluginApiHelp_Click(object sender, RoutedEventArgs e) => await ShowHelpAsync("plugin-api");
}
