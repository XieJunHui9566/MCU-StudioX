namespace StudioX.Desktop;

using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;

public partial class Ag32IpWizardView : UserControl
{
    private readonly Ag32IpLayout[] templates = Ag32IpLibraryService.Templates();
    private readonly List<TextBox> fields = [];
    private bool writing;
    internal bool IsWriting => writing;
    internal event Action? Created;
    internal Ag32IpPackage? Package
    {
        get; private set;
    }
    internal string? ManifestPath
    {
        get; private set;
    }

    internal Ag32IpWizardView(bool canMount = true)
    {
        InitializeComponent();
        Mount.IsChecked = Mount.IsEnabled = canMount;
        Key.TextChanged += (_, _) => Refresh();
        Display.TextChanged += (_, _) => Refresh();
        Release.TextChanged += (_, _) => Refresh();
        Basis.Items.Add("AHB-Lite · 自定义控制与状态寄存器");
        foreach (var t in templates)
        {
            Basis.Items.Add($"{t.Title} · {t.Id}");
        }
        Basis.SelectedIndex = 0;
    }

    private void Basis_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Basis.SelectedIndex < 0)
        {
            return;
        }
        fields.Clear();
        Inputs.Children.Clear();
        void Field(string label, int value)
        {
            var row = new StackPanel { Margin = new Thickness(0, 0, 14, 8) };
            row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 4) });
            var edit = new TextBox { MinWidth = 100, MaxLength = 8, Text = value.ToString() };
            edit.TextChanged += (_, _) => Refresh();
            fields.Add(edit);
            row.Children.Add(edit);
            Inputs.Children.Add(row);
        }
        if (Basis.SelectedIndex == 0)
        {
            Field("位宽 1–32", 4);
            Field("读写 RW", 1);
            Field("只写 WO", 1);
            Field("只读 RO", 2);
        }
        else
        {
            var template = templates[Basis.SelectedIndex - 1];
            foreach (var p in template.Parameters)
            {
                Field($"{p.Label} · {p.Minimum}–{p.Maximum}", p.DefaultValue);
            }
        }
        ParameterTitle.Visibility = fields.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Refresh();
    }

    private void Refresh()
    {
        Package = null;
        Create.IsEnabled = false;
        Files.Text = Summary.Text = "";
        try
        {
            var defaults = new int[fields.Count];
            for (int i = 0; i < defaults.Length; i++)

            {
                if (!int.TryParse(fields[i].Text, out defaults[i]))
                {
                    Warning.Text = "默认参数请输入整数。";
                    return;
                }
            }
            var name = Basis.SelectedIndex == 0 ? null : templates[Basis.SelectedIndex - 1].Id;
            var package = Ag32IpLibraryService.Create(name, Key.Text.Trim(), Display.Text.Trim(), Release.Text.Trim(), defaults);
            Summary.Text = Ag32IpLibraryService.Describe(package);
            Files.Text = $"{package.Descriptor.Id}/　ip.json · core.v · tb.v" + (package.Driver == null ? "" : " · driver.h.in");
            Warning.Text = "";
            Package = package;
            Create.IsEnabled = true;
        }
        catch (StudioXException ex)
        {
            Warning.Text = ex.Message;
        }
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (Package == null || writing)
        {
            return;
        }
        var picker = new OpenFolderDialog { Title = $"选择父目录，将新建 {Package.Descriptor.Id} 子目录" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }
        writing = true;
        IsEnabled = false;
        try
        {
            ManifestPath = await Ag32IpLibraryService.ExportAsync(Package, picker.FolderName);
        }
        catch (Exception ex) when (ex is StudioXException or IOException or UnauthorizedAccessException)
        {
            Warning.Text = ex.Message;
            return;
        }
        finally
        {
            writing = false;
            IsEnabled = true;
        }
        Created?.Invoke();
    }
}
