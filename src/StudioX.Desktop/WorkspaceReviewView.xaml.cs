namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StudioX.Application.CodeIntelligence;
using StudioX.Application.Editing;

public partial class WorkspaceReviewView : UserControl
{
    private sealed record MatchRow(int Offset, int Line, int Column, string Text);
    public Action? ApplyRequested
    {
        get; set;
    }
    public Action? UndoRequested
    {
        get; set;
    }
    public Action<WorkspaceFileChange, int>? NavigateRequested
    {
        get; set;
    }
    public WorkspaceReviewView()
    {
        InitializeComponent();
    }
    public IReadOnlyList<WorkspaceFileChange> SelectedChanges => Files.Items.Cast<WorkspaceChangeRow>().Where(r => r.Selected && r.Change.CanApply).Select(r => r.Change).ToArray();
    public void SetResult(IReadOnlyList<WorkspaceFileChange> changes, string message)
    {
        Files.ItemsSource = changes.Select(c => new WorkspaceChangeRow(c)).ToArray();
        Status.Text = message;
        Apply.IsEnabled = changes.Any(c => c.CanApply);
        Files.SelectedIndex = changes.Count > 0 ? 0 : -1;
        if (changes.Count == 0)
        {
            Before.Clear();
            After.Clear();
            Matches.ItemsSource = null;
        }
    }
    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        ApplyRequested?.Invoke();
    }
    private void Undo_Click(object sender, RoutedEventArgs e) => UndoRequested?.Invoke();
    private void File_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Files.SelectedItem is not WorkspaceChangeRow row)
        {
            return;
        }
        // 预览显示有界，实际计划保留完整文本；不把显示截断当作待写内容。
        string Preview(string value) => value.Length <= 200000 ? value : value[..200000] + "\n[预览已截断；修改计划保留全文]";
        Before.Text = Preview(row.Change.Before);
        After.Text = Preview(row.Change.After);
        Matches.ItemsSource = row.Change.Matches.Select(m =>
        {
            var at = CodePositions.FromOffset(row.Change.Before, m.Start);
            var start = m.Start - at.Character;
            var end = row.Change.Before.IndexOf('\n', m.Start);
            if (end < 0)
            {
                end = row.Change.Before.Length;
            }
            return new MatchRow(m.Start, at.Line + 1, at.Character + 1, row.Change.Before[start..Math.Min(end, start + 500)].TrimEnd('\r'));
        }).ToArray();
    }
    private void Match_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Files.SelectedItem is WorkspaceChangeRow file && Matches.SelectedItem is MatchRow match)
        {
            NavigateRequested?.Invoke(file.Change, match.Offset);
        }
    }
}
