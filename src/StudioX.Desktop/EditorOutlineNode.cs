namespace StudioX.Desktop;

using System.ComponentModel;
using StudioX.Application.CodeIntelligence;

/// <summary>文件结构只保存符号和展开状态，界面容器由 TreeView 按可见范围创建与回收。</summary>
internal sealed class EditorOutlineNode : INotifyPropertyChanged
{
    public CodeDocumentSymbol? Symbol
    {
        get; init;
    }
    public string? ExpansionKey
    {
        get; init;
    }
    public bool IsExpanded
    {
        get; set;
    }
    public bool IsGroup
    {
        get; init;
    }
    public bool IsEnabled => IsGroup || Symbol != null;
    public bool Focusable => Symbol != null;
    public bool NeedsVariables
    {
        get; set;
    }
    public bool IsLocal
    {
        get; init;
    }
    public IReadOnlyList<EditorOutlineNode> Children { get; private set; } = [];
    public string Label
    {
        get;
    }
    public string? Hint
    {
        get;
    }
    public string? Line => Symbol is null ? null : (Symbol.SelectionRange.Start.Line + 1).ToString();
    public string? Glyph => Style.Glyph;
    public string GlyphColor => Style.Color;
    public string AccessibleName => Symbol is null ? Label : $"{Kind} {Label}，第 {Line} 行";
    public string? ToolTip => Symbol is null ? Hint :
        $"{Kind}  {Label}" + (Symbol.Detail.Length > 0 ? "\n" + Symbol.Detail : "") + $"\n第 {Line} 行";
    public event PropertyChangedEventHandler? PropertyChanged;

    public EditorOutlineNode(string label, IReadOnlyList<EditorOutlineNode>? children = null, string? hint = null)
    {
        Label = label;
        Children = children ?? [];
        Hint = hint;
    }

    public void SetChildren(IReadOnlyList<EditorOutlineNode> children)
    {
        Children = children;
        PropertyChanged?.Invoke(this, new(nameof(Children)));
    }

    private string Kind => IsLocal && Symbol is { } symbol
        ? symbol.Detail.Split('·', 2)[0].Trim() : Style.Kind;

    private (string? Glyph, string Color, string Kind) Style => Symbol?.Kind switch
    {
        null => (null, "Transparent", ""),
        255 => ("N", "#63BC92", "节点"),
        256 => ("p", "#58B9D8", "属性"),
        >= MarkdownOutlineParser.FirstHeading and < MarkdownOutlineParser.FirstHeading + 6 =>
            ($"H{Symbol.Kind - MarkdownOutlineParser.FirstHeading + 1}", "#58B9D8", $"{Symbol.Kind - MarkdownOutlineParser.FirstHeading + 1} 级标题"),
        6 or 9 or 12 => ("f", "#D5A859", "函数"),
        7 or 8 => ("m", "#58B9D8", "成员变量"),
        13 => ("v", "#62A2F5", "变量"),
        14 => ("c", "#AD8BE8", "常量"),
        5 or 10 or 11 or 23 or 26 => ("{}", "#63BC92", "类型"),
        22 => ("e", "#AD8BE8", "枚举项"),
        _ => ("#", "#AD8BE8", "声明")
    };
}
