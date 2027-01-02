namespace StudioX.Desktop;

using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using StudioX.Application;
using StudioX.Foundation;

/// <summary>只把工程文档转为可选择的 WPF 文本。路径解析和导航由当前编辑器会话控制。</summary>
internal sealed partial class ProjectMarkdownRenderer
{
    internal const int MaxCharacters = 256 * 1024;
    private static readonly FontFamily Mono = new("Consolas, Microsoft YaHei UI");
    private readonly Action<string> navigate;
    private readonly Func<string, ImageSource?> resolveImage;
    private readonly HashSet<string> anchors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> suffixes = new(StringComparer.OrdinalIgnoreCase);
    private int budget = 8000;
    private int images;

    private ProjectMarkdownRenderer(Action<string> navigate, Func<string, ImageSource?> resolveImage)
    {
        this.navigate = navigate;
        this.resolveImage = resolveImage;
    }

    internal static FlowDocument Render(string markdown, Action<string> navigate, Func<string, ImageSource?> resolveImage)
    {
        if (markdown.Length > MaxCharacters)

        {
            throw new InvalidOperationException("文档较长，请使用源码模式查看完整内容。");
        }
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length > 8192)

        {
            throw new InvalidOperationException("文档行数过多，请使用源码模式查看完整内容。");
        }
        try
        {
            EditorTextSafety.Validate(markdown);
            return new ProjectMarkdownRenderer(navigate, resolveImage).Build(lines);
        }
        catch (StudioXException error)
        {
            throw new InvalidOperationException(error.Message, error);
        }
    }

    // 同时限制行内标记、表格单元格等对象，避免很短的源文件展开为大量 WPF 元素。
    private void Reserve(int count = 1)
    {
        budget -= count;
        if (budget < 0)

        {
            throw new InvalidOperationException("文档结构过于复杂，请使用源码模式查看完整内容。");
        }
    }

    private FlowDocument Build(string[] lines)
    {
        var document = new FlowDocument { TextAlignment = TextAlignment.Left, PagePadding = new(18, 12, 18, 24) };
        document.SetResourceReference(TextElement.FontFamilyProperty, "WorkbenchFontFamily");
        document.SetResourceReference(TextElement.FontSizeProperty, "WorkbenchFontSize");
        document.SetResourceReference(TextElement.ForegroundProperty, "Text");
        var body = new StringBuilder();
        void FlushParagraph()
        {
            if (body.Length == 0)
            {
                return;
            }
            document.Blocks.Add(ParagraphOf(body.ToString()));
            body.Clear();
        }
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            var next = i + 1 < lines.Length ? lines[i + 1].Trim() : "";
            if (line.Length == 0)
            {
                FlushParagraph();
                continue;
            }
            Block block;
            if (line.StartsWith("~~~", StringComparison.Ordinal) || line.StartsWith("```", StringComparison.Ordinal))
            {
                int length = CountPrefix(line, line[0]);
                int start = ++i;
                for (; i < lines.Length; i++)
                {
                    var end = lines[i].Trim();
                    if (end.Length >= length && CountPrefix(end, line[0]) == end.Length)
                    {
                        break;
                    }
                }
                block = new Paragraph(new Run(string.Join("\n", lines, start, i - start)))
                {
                    FontFamily = Mono,
                    Padding = new(10, 8, 10, 8),
                    Margin = new(0, 2, 0, 12)
                };
                block.SetResourceReference(TextElement.BackgroundProperty, "ToolSurface");
            }
            else if (CountPrefix(line, '#') is >= 1 and <= 6 and var level &&
                (line.Length == level || char.IsWhiteSpace(line[level])))
            {
                var text = line[level..].Trim();
                int n = text.TrimEnd('#').Length;
                if (n > 0 && n < text.Length && char.IsWhiteSpace(text[n - 1]))
                {
                    text = text[..n].TrimEnd();
                }
                block = Heading(text, level);
            }
            else if (line.StartsWith('>'))
            {
                var quote = new Section { BorderThickness = new(3, 0, 0, 0), Padding = new(12, 6, 8, 6), Margin = new(0, 2, 0, 12) };
                quote.SetResourceReference(Block.BorderBrushProperty, "Accent");
                quote.SetResourceReference(TextElement.BackgroundProperty, "ToolSurface");
                do
                {
                    var content = ParagraphOf(lines[i].TrimStart()[1..].TrimStart());
                    content.Margin = new(0, 2, 0, 2);
                    quote.Blocks.Add(content);
                    i++;
                } while (i < lines.Length && lines[i].TrimStart().StartsWith('>'));
                i--;
                block = quote;
            }
            else if (line[0] is '-' or '*' or '_' && line.Count(c => !char.IsWhiteSpace(c)) >= 3 &&
                line.All(c => c == line[0] || char.IsWhiteSpace(c)))
            {
                block = new Paragraph { BorderThickness = new(0, 1, 0, 0), Margin = new(0, 5, 0, 5), FontSize = 1 };
                block.SetResourceReference(Block.BorderBrushProperty, "Border");
            }
            else if (ListMarker(line, out int skip, out bool task))
            {
                int indent = Math.Min(6, (lines[i].Length - lines[i].TrimStart().Length) / 2);
                var item = ParagraphOf(line[skip..].TrimStart());
                item.Margin = new(20 + indent * 16, 0, 0, 5);
                item.TextIndent = -18;
                string prefix = task ? (line[3] == ' ' ? "☐" : "☑") : char.IsAsciiDigit(line[0]) ? line[..skip] : "•";
                var marker = new Run(prefix + "  ");
                marker.SetResourceReference(TextElement.ForegroundProperty, task && line[3] != ' ' ? "DiagnosticSuccess" : "Muted");
                if (item.Inlines.FirstInline is { } first)
                {
                    item.Inlines.InsertBefore(first, marker);
                }
                else
                {
                    item.Inlines.Add(marker);
                }
                block = item;
            }
            else if (next.Length > 0 && next[0] is '=' or '-' && CountPrefix(next, next[0]) == next.Length)
            {
                block = Heading(line, next[0] == '=' ? 1 : 2);
                i++;
            }
            else if (line.Contains('|') && next.Contains('|') && next.Contains('-') && TryTable(lines, ref i) is { } table)
            {
                block = table;
            }
            else
            {
                if (body.Length + 1 + line.Length > EditorTextSafety.MaximumLineLength)
                {
                    FlushParagraph();
                }
                if (body.Length > 0)
                {
                    body.Append(lines[i - 1].EndsWith("  ", StringComparison.Ordinal) ? '\n' : ' ');
                }
                body.Append(line);
                continue;
            }
            FlushParagraph();
            Reserve();
            document.Blocks.Add(block);
        }
        FlushParagraph();
        return document;
    }

    private static int CountPrefix(string text, char mark)
    {
        int i = 0;
        while (i < text.Length && text[i] == mark)
        {
            i++;
        }
        return i;
    }

    private static bool ListMarker(string line, out int skip, out bool task)
    {
        skip = 1;
        task = false;
        if (line[0] is '-' or '+' or '*')
        {
            if (line.Length < 2 || !char.IsWhiteSpace(line[1]))
            {
                return false;
            }
            if (line.Length >= 5 && line[2] == '[' && line[3] is ' ' or 'x' or 'X' && line[4] == ']' &&
                (line.Length == 5 || char.IsWhiteSpace(line[5])))
            {
                skip = 5;
                task = true;
            }
            return true;
        }
        if (!char.IsAsciiDigit(line[0]))
        {
            return false;
        }
        while (skip < line.Length && char.IsAsciiDigit(line[skip]))
        {
            skip++;
        }
        return skip <= 9 && skip + 1 < line.Length && line[skip++] is '.' or ')' && char.IsWhiteSpace(line[skip]);
    }

    private Paragraph Heading(string text, int level)
    {
        var heading = ParagraphOf(text);
        heading.Margin = new(0, level == 1 ? 6 : 12, 0, 8);
        heading.FontWeight = level <= 2 ? FontWeights.Bold : FontWeights.SemiBold;
        if (level <= 3)
        {
            heading.SetResourceReference(TextElement.FontSizeProperty, "WorkbenchHeadingSize");
        }
        if (level == 1)
        {
            heading.BorderThickness = new(0, 0, 0, 1);
            heading.Padding = new(0, 0, 0, 8);
            heading.SetResourceReference(Block.BorderBrushProperty, "Border");
        }
        var root = Anchor(new TextRange(heading.ContentStart, heading.ContentEnd).Text);
        var id = root;
        int suffix = suffixes.GetValueOrDefault(root);
        while (!anchors.Add(id))
        {
            id = root + "-" + ++suffix;
        }
        suffixes[root] = suffix;
        heading.Tag = id;
        return heading;
    }

    internal static string Anchor(string text)
    {
        var result = new StringBuilder();
        foreach (char c in text.Trim())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_')
            {
                result.Append(char.ToLowerInvariant(c));
            }
            else if (char.IsWhiteSpace(c))
            {
                result.Append('-');
            }
        }
        return result.ToString();
    }

    private Paragraph ParagraphOf(string text)
    {
        Reserve();
        var paragraph = new Paragraph { Margin = new(0, 0, 0, 9) };
        AddInlines(paragraph.Inlines, text, 0);
        return paragraph;
    }
}
