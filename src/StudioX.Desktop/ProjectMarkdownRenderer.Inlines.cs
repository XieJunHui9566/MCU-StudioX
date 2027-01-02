namespace StudioX.Desktop;

using System.Net;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using StudioX.Application;

internal sealed partial class ProjectMarkdownRenderer
{
    private void AddInlines(InlineCollection target, string text, int depth)
    {
        void Plain(string part)
        {
            if (part.Length == 0)
            {
                return;
            }
            Reserve();
            target.Add(new Run(Decoded(part)));
        }

        int start = 0;
        // 嵌套深度和查找范围有界。无法配对的标记按原文保留，HTML 也只作为文本显示。
        for (int i = 0; depth < 4 && i < text.Length; i++)
        {
            if (text[i] is not ('\\' or '`' or '*' or '_' or '~' or '!' or '[' or '<'))
            {
                continue;
            }
            int length = Math.Min(2048, text.Length - i);
            var rest = text.AsSpan(i, length);
            if (rest.Length < 2)
            {
                break;
            }
            Inline element;
            int size;
            if (rest[0] == '\\' && char.IsAscii(rest[1]) && (char.IsPunctuation(rest[1]) || char.IsSymbol(rest[1])))
            {
                element = new Run(rest[1].ToString());
                size = 2;
            }
            else if (rest[0] is '[' or '!' && TryLink(rest, out var label, out var destination, out size))
            {
                element = rest[0] == '!' ? Picture(label, destination) : Link(label, destination);
            }
            else if (rest[0] == '<' && rest.IndexOf('>') is > 1 and var end &&
                (rest.StartsWith("<https://", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("<http://", StringComparison.OrdinalIgnoreCase)))
            {
                var address = rest[1..end].ToString();
                element = Link(address, address);
                size = end + 1;
            }
            else if (rest[0] is '`' or '*' or '_' or '~')
            {
                char marker = rest[0];
                if (marker == '_' && i > 0 && char.IsLetterOrDigit(text[i - 1]))
                {
                    continue;
                }
                int width = rest[1] == marker ? 2 : 1;
                if (marker == '~' && width < 2)
                {
                    continue;
                }
                if (marker != '~' && width == 2 && rest.Length > 2 && rest[2] == marker)
                {
                    width++;
                }
                int count = rest[width..].IndexOf(rest[..width], StringComparison.Ordinal);
                if (count <= 0)
                {
                    continue;
                }
                size = count + 2 * width;
                string content = rest.Slice(width, count).ToString();
                if (marker == '`')
                {
                    element = new Run(content) { FontFamily = Mono };
                    element.SetResourceReference(TextElement.BackgroundProperty, "Panel");
                }
                else
                {
                    if (char.IsWhiteSpace(content[0]) || char.IsWhiteSpace(content[^1]))
                    {
                        continue;
                    }
                    var span = new Span();
                    if (marker == '~')
                    {
                        span.TextDecorations = TextDecorations.Strikethrough;
                    }
                    else
                    {
                        if (width >= 2)
                        {
                            span.FontWeight = FontWeights.Bold;
                        }
                        if (width != 2)
                        {
                            span.FontStyle = FontStyles.Italic;
                        }
                    }
                    AddInlines(span.Inlines, content, depth + 1);
                    element = span;
                }
            }
            else
            {
                continue;
            }
            Plain(text[start..i]);
            Reserve();
            target.Add(element);
            start = i + size;
            i = start - 1;
        }
        Plain(text[start..]);
    }

    private static bool TryLink(ReadOnlySpan<char> text, out string label, out string destination, out int size)
    {
        label = destination = "";
        size = 0;
        int open = text[0] == '!' ? 1 : 0;
        if (text[open] != '[')
        {
            return false;
        }
        int end = text.IndexOf(']');
        if (end < open + 1 || end + 1 >= text.Length || text[end + 1] != '(' ||
            text[(open + 1)..end].ContainsAny('[', '\n'))
        {
            return false;
        }
        int depth = 1;
        for (int i = end + 2; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                return false;
            }
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '(' or ')')
            {
                i++;
                continue;
            }
            if (text[i] == '(')
            {
                depth++;
            }
            if (text[i] != ')' || --depth != 0)
            {
                continue;
            }
            var value = text[(end + 2)..i].Trim();
            int title = value.IndexOf(" \"", StringComparison.Ordinal);
            if (title > 0 && value[^1] == '"')
            {
                value = value[..title].TrimEnd();
            }
            if (value.Length > 1 && value[0] == '<' && value[^1] == '>')
            {
                value = value[1..^1];
            }
            if (value.IsEmpty)
            {
                return false;
            }
            label = text[(open + 1)..end].ToString();
            destination = value.ToString().Replace("\\(", "(").Replace("\\)", ")");
            size = i + 1;
            return true;
        }
        return false;
    }

    private static string Decoded(string text)
    {
        // 数字实体可能将原本普通的 ASCII 还原为二进制字符或超长组合簇。
        var value = WebUtility.HtmlDecode(text);
        if (value != text)
        {
            EditorTextSafety.Validate(value);
        }
        return value;
    }

    private Hyperlink Link(string label, string destination)
    {
        var link = new Hyperlink(new Run(label.Length == 0 ? destination : Decoded(label)))
        {
            ToolTip = destination,
            TextDecorations = TextDecorations.Underline
        };
        link.SetResourceReference(TextElement.ForegroundProperty, "Accent");
        // 不设置 NavigateUri，避免 WPF 自动打开文档给出的地址。
        link.Click += (_, args) =>
        {
            args.Handled = true;
            navigate(destination);
        };
        return link;
    }

    private Inline Picture(string alt, string destination)
    {
        string name = string.IsNullOrWhiteSpace(alt) ? destination : alt;
        if (++images <= 24 && resolveImage(destination) is { } source)
        {
            var image = new Image
            {
                Source = source,
                ToolTip = name,
                MaxHeight = 360,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly
            };
            AutomationProperties.SetName(image, name);
            return new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Center };
        }
        var fallback = new Run("〔图片 · " + name + "〕") { ToolTip = destination };
        fallback.SetResourceReference(TextElement.ForegroundProperty, "Muted");
        return fallback;
    }
}
