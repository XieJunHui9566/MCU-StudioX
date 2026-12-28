namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Application;
using StudioX.Engine;

public partial class Ag32IpReviewView : UserControl
{
    internal Ag32IpReviewView(Ag32IpPackage package, string message, string action)
    {
        InitializeComponent();
        Summary.Text = message + "\n\n" + Ag32IpLibraryService.Describe(package);
        Manifest.Text = Ag32IpLibraryService.Manifest(package.Layout!);
        Core.Text = package.Verilog;
        Bench.Text = package.Bench;
        Driver.Text = package.Driver ?? "";
        if (package.Driver == null)
        {
            DriverTab.Visibility = Visibility.Collapsed;
        }
        Accept.Content = action;
    }
}
