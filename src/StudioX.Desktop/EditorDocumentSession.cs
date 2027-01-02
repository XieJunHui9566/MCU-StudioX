namespace StudioX.Desktop;

using System.Windows.Controls;
using ICSharpCode.AvalonEdit.Document;
using StudioX.Application;

internal enum MarkdownMode
{
    Source, Split, Preview
}

/// <summary>每个标签持有自己的文本、保存基线和视图位置；编辑控件可复用，撤销栈不可共用。</summary>
internal sealed class EditorDocumentSession
{
    // 只在后台构建正文与行索引。交给窗口线程后，后台不再访问此文档，控件也只在窗口线程创建。
    internal sealed class Prepared
    {
        public SourceDocument Source
        {
            get;
        }
        public TextDocument Buffer
        {
            get;
        }
        public bool HasDraft
        {
            get;
        }

        public Prepared(SourceDocument source, Thread owner, string? draft = null, CancellationToken token = default)
        {
            Source = source;
            var text = draft ?? source.Text;
            EditorTextSafety.Validate(text, token);
            HasDraft = text != source.Text;
            Buffer = new(text);
            Buffer.SetOwnerThread(owner);
        }
    }

    private bool? changedSinceSave;
    public EditorDocumentSession(SourceDocument source) : this(new Prepared(source, Thread.CurrentThread))
    {
    }

    public EditorDocumentSession(Prepared prepared)
    {
        Source = prepared.Source;
        Buffer = prepared.Buffer;
        changedSinceSave = prepared.HasDraft;
        // Changed 逐项通知，包含批量修改、撤销以及暂时摘掉 TextChanged 的磁盘同步。
        Buffer.Changed += (_, _) => changedSinceSave = null;
    }

    public SourceDocument Source
    {
        get;
        set
        {
            field = value;
            changedSinceSave = null;
        }
    }
    public int Group
    {
        get; set;
    }
    public TextDocument Buffer
    {
        get;
    }
    public MarkdownMode? MarkdownView
    {
        get; set;
    }
    public double PreviewOffset
    {
        get; set;
    }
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
        (changedSinceSave ??= Buffer.TextLength != Source.Text.Length || !string.Equals(Buffer.Text, Source.Text, StringComparison.Ordinal));
}
