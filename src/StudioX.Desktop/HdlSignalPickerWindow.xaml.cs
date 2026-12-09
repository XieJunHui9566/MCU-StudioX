namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

internal partial class HdlSignalPickerWindow : Window
{
    private sealed class SignalChoice(string name, bool selected)
    {
        public string Name { get; } = name;
        public bool IsSelected { get; set; } = selected;
    }

    private readonly SignalChoice[] choices;
    public string[] SelectedSignals { get; private set; } = [];

    public HdlSignalPickerWindow(string[] signals, string[] recorded)
    {
        var selected = recorded.ToHashSet(StringComparer.Ordinal);
        choices = signals.Select(name => new SignalChoice(name, selected.Contains(name))).ToArray();
        InitializeComponent();
        var view = CollectionViewSource.GetDefaultView(choices);
        view.Filter = item => ((SignalChoice)item).Name.Contains(FilterText.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        SignalList.ItemsSource = view;
        UpdateCount();
        Loaded += (_, _) => FilterText.Focus();
    }

    private void Filter_Changed(object sender, TextChangedEventArgs e)
    {
        if (SignalList?.ItemsSource is System.ComponentModel.ICollectionView view)
        {
            view.Refresh();
            UpdateCount();
        }
    }

    private void UpdateCount() => PickerStatus.Text = SignalList.Items.Count == 0
        ? "没有匹配信号。" : $"显示 {SignalList.Items.Count} / {choices.Length} 条信号。";

    private void RecordAll_Click(object sender, RoutedEventArgs e)
    {
        SelectedSignals = [];
        DialogResult = true;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        var selected = choices.Where(choice => choice.IsSelected).Select(choice => choice.Name).ToArray();
        if (selected.Length == 0)
        {
            PickerStatus.Text = "请至少勾选一条信号，或点击「记录全部」。";
            return;
        }
        SelectedSignals = selected;
        DialogResult = true;
    }
}
