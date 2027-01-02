namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StudioX.Application;
using StudioX.Application.CodeIntelligence;
using StudioX.Application.Editing;

public partial class WorkspaceSearchView : UserControl
{
    private sealed class FileRow(WorkspaceFileChange change, bool preview)
    {
        public WorkspaceFileChange Change => change;
        public bool Preview => preview;
        public bool Selected { get; set; } = change.CanApply;
        public string Path => change.Path;
        public string Name => System.IO.Path.GetFileName(Path);
        public string? Folder => System.IO.Path.GetDirectoryName(Path)?.Replace('\\', '/');
        public string Hint => Path + (change.Source.IsReadOnly ? " · 只读" : "");
        public FileIcon Image => new() { FileName = Name, Width = 16, Height = 16 };
        public int Count => change.Matches.Count;
    }

    private sealed class HitRow(FileRow file, TextSearchMatch match)
    {
        public FileRow File => file;
        public TextSearchMatch Match => match;
        private string Text => file.Change.Before;
        private CodePosition Position => CodePositions.FromOffset(Text, match.Start);
        public int Line => Position.Line + 1;
        public bool Preview => file.Preview && file.Change.CanApply;
        public string Prefix
        {
            get
            {
                var column = Position.Character;
                var prefix = Text[(match.Start - Math.Min(column, 12))..match.Start].TrimStart();
                return column > 12 && prefix.Length == 12 ? "…" + prefix : prefix;
            }
        }
        public string MatchText => match.Length == 0 ? "│" : Short(Text, match.Start, match.Length);
        public string NewText => Preview ? " → " + (match.Replacement.Length == 0 ? "删除" : Short(match.Replacement, 0, match.Replacement.Length)) : "";
        public string Suffix
        {
            get
            {
                var start = match.Start + match.Length;
                var trailing = Text.AsSpan(start, Math.Min(100, Text.Length - start));
                var end = trailing.IndexOfAny('\r', '\n');
                return (end < 0 ? trailing : trailing[..end]).ToString();
            }
        }
        public string Hint => $"{file.Path}  ·  {Line}:{Position.Character + 1}\n{Prefix}{MatchText}{NewText}{Suffix}";
        // 限制的是侧栏中用于渲染的短摘录，应用和跳转始终使用原始快照、偏移与替换串。
        private static string Short(string text, int start, int length) =>
            text.Substring(start, Math.Min(length, 100)).ReplaceLineEndings("↵") + (length > 100 ? "…" : "");
    }

    public Action<bool>? SearchRequested
    {
        get; set;
    }
    public Action? ApplyRequested
    {
        get; set;
    }
    public Action? UndoRequested
    {
        get; set;
    }
    public Action? HideRequested
    {
        get; set;
    }
    public Action<WorkspaceFileChange, TextSearchMatch>? NavigateRequested
    {
        get; set;
    }
    private FileRow[] rows = [];
    private bool updating;
    public WorkspaceSearchView() => InitializeComponent();
    public bool IsReplacing => ReplaceMode.IsChecked == true;
    public TextSearchOptions Options => new(Pattern.Text, MatchCase.IsChecked == true, WholeWord.IsChecked == true, Regex.IsChecked == true);
    public IReadOnlyList<WorkspaceFileChange> SelectedChanges =>
        rows.Where(r => r.Preview && r.Selected && r.Change.CanApply).Select(r => r.Change).ToArray();

    public void BeginSearch(string? selection, bool replace)
    {
        updating = true;
        var changed = !string.IsNullOrEmpty(selection) && Pattern.Text != selection;
        if (changed && selection is not null)
        {
            Pattern.Text = selection;
        }
        ReplaceMode.IsChecked = replace;
        updating = false;
        var input = replace && Pattern.Text.Length != 0 ? Replacement : Pattern;
        input.Focus();
        input.SelectAll();
        if (rows.Length == 0 || rows[0].Preview != replace || changed)

        {
            SearchRequested?.Invoke(false);
        }
    }

    public void SetResult(IReadOnlyList<WorkspaceFileChange> changes, string message, bool preview = false)
    {
        Results.Items.Clear();
        Status.Text = message;
        rows = changes.Select(change => new FileRow(change, preview)).ToArray();
        foreach (var file in rows)
        {
            Results.Items.Add(new TreeViewItem
            {
                Header = file,
                HeaderTemplate = (DataTemplate)Resources["FileRow"],
                ItemTemplate = (DataTemplate)Resources["HitRow"],
                ItemsSource = file.Change.Matches.Select(match => new HitRow(file, match)).ToArray(),
                IsExpanded = true
            });
        }
        Apply.Visibility = rows.Any(r => r.Preview && r.Change.CanApply) ? Visibility.Visible : Visibility.Collapsed;
        Apply.IsEnabled = SelectedChanges.Count > 0;
    }

    public void Clear()
    {
        updating = true;
        Pattern.Clear();
        Replacement.Clear();
        MatchCase.IsChecked = WholeWord.IsChecked = Regex.IsChecked = false;
        Include.Text = "*";
        Exclude.Clear();
        IncludeDevice.IsChecked = Filters.IsChecked = ReplaceMode.IsChecked = false;
        updating = false;
        Undo.Visibility = Visibility.Collapsed;
        SetResult([], "");
    }

    private void Input_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
        {
            return;
        }
        PatternHint.Visibility = Pattern.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ReplaceHint.Visibility = Replacement.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!updating)
        {
            SearchRequested?.Invoke(false);
        }
    }
    private void Refresh_Click(object sender, RoutedEventArgs e) => SearchRequested?.Invoke(true);
    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        updating = true;
        Pattern.Clear();
        Replacement.Clear();
        updating = false;
        SearchRequested?.Invoke(true);
        Pattern.Focus();
    }
    private void Apply_Click(object sender, RoutedEventArgs e) => ApplyRequested?.Invoke();
    private void Undo_Click(object sender, RoutedEventArgs e) => UndoRequested?.Invoke();
    private void Hide_Click(object sender, RoutedEventArgs e) => HideRequested?.Invoke();
    private void Selection_Click(object sender, RoutedEventArgs e) => Apply.IsEnabled = SelectedChanges.Count > 0;
    private void File_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FileRow file } && e.ClickCount == 1 &&
            Results.Items.Cast<TreeViewItem>().FirstOrDefault(i => i.Header == file) is { } group)

        {
            group.IsExpanded = !group.IsExpanded;
        }
    }
    private void Hit_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: HitRow hit })

        {
            NavigateRequested?.Invoke(hit.File.Change, hit.Match);
        }
    }
    private void Pane_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideRequested?.Invoke();
        }
        else if (e.Key == Key.Enter && Results.IsKeyboardFocusWithin && Results.SelectedItem is HitRow hit)

        {
            NavigateRequested?.Invoke(hit.File.Change, hit.Match);
        }
        else if (e.Key == Key.Enter && Keyboard.FocusedElement is TextBox)
        {
            SearchRequested?.Invoke(true);
        }
        else
        {
            return;
        }
        e.Handled = true;
    }
    private void Pane_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        Form.MaxHeight = Math.Max(100, ActualHeight - 130);
        DockPanel.SetDock(OptionsBar, ActualWidth < 155 + FontSize * 4 ? Dock.Bottom : Dock.Right);
    }
}
