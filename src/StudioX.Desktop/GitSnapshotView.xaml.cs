namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Application;

public partial class GitSnapshotView : UserControl
{
    internal sealed record FileRow(GraphicalSnapshotChange Change)
    {
        public string Label => Change.Kind + (Change.AtRisk > 0 ? $" · {Change.AtRisk} 个用户区待核对" : "");
    }

    private sealed record Scope(string? Name)
    {
        public override string ToString() => Name == null ? "整个文件" : $"用户区 {Name}";
    }

    internal string? SelectedRegion => (Region.SelectedItem as Scope)?.Name;
    internal bool IsStale
    {
        get; private set;
    }
    internal GraphicalSnapshotReport? Report
    {
        get; private set;
    }
    internal GraphicalSnapshotPreview? Recovery
    {
        get; private set;
    }
    internal EditorDocumentSession? MergeEditor
    {
        get; private set;
    }
    internal object? MergeVersion
    {
        get; private set;
    }
    internal GraphicalSnapshotChange? SelectedChange => (Changes.SelectedItem as FileRow)?.Change;

    public GitSnapshotView()
    {
        InitializeComponent();
        Side.ItemsSource = new[] { "差异", "当前磁盘", "恢复点", "预览结果" };
        Side.SelectedIndex = 0;
        Changes.SelectionChanged += (_, _) =>
        {
            var row = SelectedChange;
            Region.ItemsSource = new[] { new Scope(null) }.Concat((row?.Regions ?? []).Select(name => new Scope(name))).ToArray();
            Region.SelectedIndex = Region.Items.Count > 1 ? 1 : 0;
            ResetPreview();
        };
        Region.SelectionChanged += (_, _) => ResetPreview();
        Side.SelectionChanged += (_, _) => DisplayPreview();
        ResetPreview();
    }

    internal void MarkStale()
    {
        IsStale = true;
        Capture.IsEnabled = false;
        ResetPreview();
        Message.Text = "磁盘文件已变化，请刷新后核对。";
    }

    internal void Display(GraphicalSnapshotReport? report)
    {
        var selected = SelectedChange?.Path;
        Report = report;
        IsStale = false;
        Capture.IsEnabled = true;
        Capture.Content = report == null ? "建立恢复点" : "更新恢复点";
        SnapshotStatus.Text = report == null ? "尚无再生成恢复点" :
            $"{report.Created.ToLocalTime():yyyy-MM-dd HH:mm}  ·  {report.Git?.Display ?? "本地快照"}  ·  保护 {report.Files} 个文件  ·  变化 {report.Changes.Count}  ·  {report.AtRisk} 个用户区待核对";
        GitNotice.Text = report?.GitChanged == true
            ? $"当前为 {report.CurrentGit!.Display}，与快照的 Git 版本不同，恢复前请核对分支与差异。"
            : report?.GitWarning ?? "";
        GitNotice.Visibility = GitNotice.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var rows = report?.Changes.OrderByDescending(x => x.AtRisk).Select(c => new FileRow(c)).ToArray() ?? [];
        Changes.ItemsSource = rows;
        Changes.SelectedItem = rows.FirstOrDefault(x => x.Change.Path == selected) ?? rows.FirstOrDefault();
        ResetPreview();
        if (report == null)

        {
            Diff.Text = "从工具栏打开厂商配置软件前，IDE 会自动建立本地恢复点。也可点击「建立恢复点」保存当前版本。";
        }
    }

    internal void ResetPreview()
    {
        Recovery = null;
        MergeEditor = null;
        MergeVersion = null;
        Apply.Content = "应用恢复";
        Apply.IsEnabled = false;
        Side.IsEnabled = false;
        Region.IsEnabled = !IsStale && Region.Items.Count > 1;
        Merge.IsEnabled = !IsStale && SelectedChange?.Kind == "修改";
        Preview.IsEnabled = !IsStale && SelectedChange != null;
        Message.Text = IsStale ? "磁盘文件已变化，请刷新后核对。" : Report?.Warnings.Count > 0
            ? string.Join("  ", Report.Warnings.Take(3)) : "本机恢复点独立于 Git 提交，恢复时保留暂存区。";
        Diff.Text = SelectedChange == null ? "当前没有待核对的文件。" : "选择预览恢复可查看文件差异。";
    }

    internal void DisplayPreview(GraphicalSnapshotPreview preview, EditorDocumentSession? editor, object? version)
    {
        Side.IsEnabled = true;
        Recovery = preview;
        MergeEditor = editor;
        MergeVersion = version;
        Side.ItemsSource = new[] { "差异", "当前磁盘", editor == null ? "恢复点" : "编辑基线", "预览结果" };
        Apply.Content = editor == null ? "应用恢复" : "写入编辑器";
        Apply.IsEnabled = !preview.Conflict && (editor != null ? !editor.Source.IsReadOnly : preview.CanRestore);
        Message.Text = preview.Conflict ? "同一区域存在冲突，已保留两侧内容，请手动核对。" :
            editor != null ? "合并结果将进入未保存的编辑器，可撤销。" :
            preview.CanRestore ? "应用后将改写磁盘文件，请先核对差异。" : "仅供查看，未改变磁盘文件。";
        Side.SelectedIndex = 0;
        DisplayPreview();
    }

    private void DisplayPreview()
    {
        if (Recovery is not { } preview)
        {
            return;
        }
        Diff.Text = Side.SelectedIndex switch
        {
            1 => preview.Current,
            2 => preview.Baseline,
            3 => preview.Proposed,
            _ => preview.Diff
        };
        Diff.ScrollToHome();
    }
}
