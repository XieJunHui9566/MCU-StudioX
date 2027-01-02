namespace StudioX.Desktop;

using StudioX.Application.CodeIntelligence;

/// <summary>只扫描原文行，标题位置与编辑器快照使用同一套 UTF-16 坐标。</summary>
internal static class MarkdownOutlineParser
{
    // 255、256 为设备树节点与属性，接下来的六种本地符号用于一级至六级标题。
    internal const int FirstHeading = 257;

    internal static IReadOnlyList<CodeDocumentSymbol> Parse(string text, CancellationToken token)
    {
        var roots = new List<CodeDocumentSymbol>();
        var parents = new Stack<(int Level, List<CodeDocumentSymbol> Children)>();
        var lineNumber = -1;
        var fence = '\0';
        var fenceLength = 0;
        var comment = false;
        ReadOnlySpan<char> previous = default;
        var previousColumn = 0;
        // CodePositions 以 LF 记录行起点，正文中的 Unicode 分隔符不能多算一行。
        foreach (var range in text.AsSpan().Split('\n'))
        {
            token.ThrowIfCancellationRequested();
            lineNumber++;
            var raw = text.AsSpan(range).TrimEnd('\r');
            var line = raw.TrimStart(' ');
            var indent = raw.Length - line.Length;
            if (fenceLength != 0)
            {
                if (indent <= 3 && line.StartsWith(fence))
                {
                    var rest = line.TrimStart(fence);
                    if (line.Length - rest.Length >= fenceLength && rest.Trim().IsEmpty)
                    {
                        fenceLength = 0;
                    }
                }
                continue;
            }
            if (comment || line.StartsWith("<!--", StringComparison.Ordinal))
            {
                comment = !line.Contains("-->", StringComparison.Ordinal);
                previous = default;
                continue;
            }
            if (indent > 3 || line.IsEmpty || line[0] == '\t')
            {
                previous = default;
                continue;
            }
            if (line[0] is '`' or '~')
            {
                var rest = line.TrimStart(line[0]);
                var count = line.Length - rest.Length;
                if (count >= 3 && (line[0] != '`' || !rest.Contains('`')))
                {
                    fence = line[0];
                    fenceLength = count;
                    previous = default;
                    continue;
                }
            }
            if (line[0] == '#')
            {
                var content = line.TrimStart('#');
                var level = line.Length - content.Length;
                if (level <= 6 && (content.IsEmpty || content[0] is ' ' or '\t'))
                {
                    var heading = content.TrimStart();
                    var column = raw.Length - heading.Length;
                    heading = heading.TrimEnd();
                    var stripped = heading.TrimEnd('#');
                    if (stripped.IsEmpty || char.IsWhiteSpace(stripped[^1]))
                    {
                        heading = stripped.TrimEnd();
                    }
                    Add(heading, level, lineNumber, column);
                    previous = default;
                    continue;
                }
            }
            if (line[0] is '=' or '-' && line.TrimStart(line[0]).TrimEnd().IsEmpty)
            {
                Add(previous, line[0] == '=' ? 1 : 2, lineNumber - 1, previousColumn);
                previous = default;
                continue;
            }
            previous = line[0] == '>' || line is ['-' or '+' or '*', ' ' or '\t', ..]
                ? default : line.TrimEnd();
            previousColumn = indent;
        }
        return roots;

        void Add(ReadOnlySpan<char> title, int level, int row, int column)
        {
            if (title.IsEmpty)
            {
                return;
            }
            while (parents.Count > 0 && parents.Peek().Level >= level)
            {
                parents.Pop();
            }
            var target = parents.Count > 0 ? parents.Peek().Children : roots;
            var children = new List<CodeDocumentSymbol>();
            var range = new CodeRange(new(row, column), new(row, column + title.Length));
            target.Add(new(title.ToString(), "", FirstHeading + level - 1, range, range, children));
            parents.Push((level, children));
        }
    }
}
