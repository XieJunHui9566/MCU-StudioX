namespace StudioX.Application;

using System.Text;

/// <summary>对照同一生成前基线计算两组行修改。重复行导致范围重叠时保守地留给用户处理。</summary>
internal static class GraphicalSnapshotEdits
{
    private sealed record Edit(int Start, int End, string Text);

    private static string[] Lines(string text)
    {
        var lines = new List<string>();
        for (var start = 0; start < text.Length;)
        {
            var length = text.AsSpan(start).IndexOfAny('\r', '\n');
            var end = length < 0 || lines.Count == 65536 ? text.Length : start + length;
            if (end < text.Length && text[end] == '\r')
            {
                end++;
            }
            if (end < text.Length && text[end] == '\n')
            {
                end++;
            }
            lines.Add(text[start..end]);
            start = end;
        }
        return [.. lines];
    }

    // 先剔除共同首尾。剩余比较过大时退回一整块差异，允许预览但不猜测块内合并。
    private static List<Edit> Changes(string[] original, string[] changed, CancellationToken token)
    {
        var result = new List<Edit>();
        var start = 0;
        var endA = original.Length;
        var endB = changed.Length;
        while (start < endA && start < endB && original[start] == changed[start])
        {
            start++;
        }
        while (endA > start && endB > start && original[endA - 1] == changed[endB - 1])
        {
            endA--;
            endB--;
        }
        if (endA == start && endB == start)
        {
            return result;
        }
        if (endA == start || endB == start || (long)(endA - start) * (endB - start) > 1_000_000)

        {
            return [new(start, endA, string.Concat(changed[start..endB]))];
        }
        var lengths = new int[endA - start + 1, endB - start + 1];
        for (var i = endA - 1; i >= start; i--)
        {
            token.ThrowIfCancellationRequested();
            for (var j = endB - 1; j >= start; j--)

            {
                lengths[i - start, j - start] = original[i] == changed[j]
                                    ? lengths[i - start + 1, j - start + 1] + 1
                                    : Math.Max(lengths[i - start + 1, j - start], lengths[i - start, j - start + 1]);
            }
        }
        var a = start;
        var b = start;
        while (a < endA || b < endB)
        {
            if (a < endA && b < endB && original[a] == changed[b])
            {
                a++;
                b++;
                continue;
            }
            var firstA = a;
            var firstB = b;
            while (a < endA || b < endB)
            {
                if (a < endA && b < endB && original[a] == changed[b])
                {
                    break;
                }
                if (b == endB || a < endA && lengths[a - start + 1, b - start] >= lengths[a - start, b - start + 1])
                {
                    a++;
                }
                else
                {
                    b++;
                }
            }
            result.Add(new(firstA, a, string.Concat(changed[firstB..b])));
        }
        return result;
    }

    internal static string? Merge(string baseline, string disk, string draft, CancellationToken token)
    {
        if (disk == draft || baseline == draft)
        {
            return disk;
        }
        if (baseline == disk)
        {
            return draft;
        }
        var original = Lines(baseline);
        var generated = Changes(original, Lines(disk), token);
        var edits = Changes(original, Lines(draft), token);
        var text = new StringBuilder();
        var cursor = 0;
        var previous = -1;
        foreach (var edit in generated.Union(edits).OrderBy(entry => entry.Start))
        {
            if (edit.Start < cursor || edit.Start == previous)
            {
                return null;
            }
            while (cursor < edit.Start)
            {
                text.Append(original[cursor++]);
            }
            text.Append(edit.Text);
            cursor = edit.End;
            previous = edit.Start;
        }
        while (cursor < original.Length)
        {
            text.Append(original[cursor++]);
        }
        return text.ToString();
    }

    internal static string Diff(string before, string after, CancellationToken token)
    {
        var output = new StringBuilder();
        var original = Lines(before);
        foreach (var change in Changes(original, Lines(after), token))
        {
            output.AppendLine($"@@ 第 {change.Start + 1} 行 @@");
            for (var i = change.Start; i < change.End; i++)
            {
                Add("-", original[i]);
            }
            foreach (var line in Lines(change.Text))
            {
                Add("+", line);
            }
            if (output.Length > 64000)
            {
                output.AppendLine("差异过长，已截断显示。");
                break;
            }
        }
        return output.ToString();

        void Add(string sign, string line)
        {
            if (output.Length > 64000)
            {
                return;
            }
            output.Append(sign).Append(' ').AppendLine(line.Length > 1024 ? line[..1024] + "…" : line.TrimEnd('\r', '\n'));
        }
    }
}
