namespace StudioX.Desktop;

using System.Windows.Controls;
using ICSharpCode.AvalonEdit.Document;
using StudioX.Application;

/// <summary>每个标签持有自己的文本、保存基线和视图位置；编辑控件可复用，撤销栈不可共用。</summary>
internal sealed class EditorDocumentSession(SourceDocument source)
{
    public SourceDocument Source { get; set; } = source;
    public int Group
    {
        get; set;
    }
    public TextDocument Buffer { get; } = new(source.Text);
    public List<(TextAnchor Start, TextAnchor End)> CollapsedFoldings { get; } = [];
    public TabItem Tab { get; } = new() { Padding = new(10, 4, 8, 4), MinHeight = 34 };
    public TextBlock Label { get; } = new() { VerticalAlignment = System.Windows.VerticalAlignment.Center, MaxWidth = 240, TextTrimming = System.Windows.TextTrimming.CharacterEllipsis };
    public bool HasDuplicateName
    {
        get; set;
    }
    public (string Path, bool Duplicate, bool Dirty, bool Missing, bool ReadOnly, string? Conflict, string? Reason)? DisplayedHeader
    {
        get; set;
    }
    public EventHandler? Changed
    {
        get; set;
    }
    public int CaretOffset
    {
        get; set;
    }
    public int SelectionStart
    {
        get; set;
    }
    public int SelectionLength
    {
        get; set;
    }
    public double VerticalOffset
    {
        get; set;
    }
    public double HorizontalOffset
    {
        get; set;
    }
    public string? DiskConflict
    {
        get; set;
    }
    // 插入和删除通常只需看长度。等长替换或撤销回原长度时仍按正文精确判断。
    public bool IsDirty => Source.IsMissing || DiskConflict is not null ||
        Buffer.TextLength != Source.Text.Length || !string.Equals(Buffer.Text, Source.Text, StringComparison.Ordinal);
}
