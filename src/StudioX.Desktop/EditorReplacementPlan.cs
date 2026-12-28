namespace StudioX.Desktop;

using ICSharpCode.AvalonEdit.Document;
using StudioX.Application;

/// <summary>只在快照上准备替换。密集修改合成一个文档事件，同时保留每次编辑对断点、折叠和导航锚点的影响。</summary>
internal sealed class EditorReplacementPlan
{
    private readonly record struct Batch(int Offset, int Length, string Text, OffsetChangeMap Map);
    private readonly Batch? batch;
    public IReadOnlyList<TextSearchMatch> Edits
    {
        get;
    }

    private EditorReplacementPlan(IReadOnlyList<TextSearchMatch> edits, Batch? batch)
    {
        Edits = edits;
        this.batch = batch;
    }

    internal static EditorReplacementPlan? Prepare(string text, IReadOnlyList<TextSearchMatch> edits,
        (int Start, int Length)? selection, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (edits.Count == 0)
        {
            return null;
        }
        if (selection is { } selected)
        {
            var match = edits.FirstOrDefault(item => item.Start == selected.Start && item.Length == selected.Length);
            if (match is null)
            {
                return null;
            }
            edits = [match];
        }

        // 删除换行、替换组合字符时，仅检查新片段会漏掉与两侧拼接后超限的行和字符簇。
        var start = text.AsSpan(0, edits[0].Start).LastIndexOfAny('\r', '\n') + 1;
        var last = edits[^1].Start + edits[^1].Length;
        var nextBreak = text.AsSpan(last).IndexOfAny('\r', '\n');
        var end = nextBreak < 0 ? text.Length : last + nextBreak;
        var length = end - start;
        var unchanged = length;
        var delta = 0;
        foreach (var edit in edits)
        {
            unchanged -= edit.Length;
            delta += edit.Replacement.Length - edit.Length;
        }
        // 少数相距很远的命中保留局部更新，避免为了几个字符重建整个文件的行索引和撤销文本。
        var dense = edits.Count >= 32 && unchanged <= edits.Count * 512;
        if (dense && length > text.Length / 2)
        {
            // AvalonEdit 只有在整份替换时才批量重建行索引，遗漏末行的换行也会退回逐行删除和插入。
            start = 0;
            end = length = text.Length;
        }
        var output = string.Create(length + delta, (text, edits, start, end, token), static (target, state) =>
        {
            var source = state.start;
            foreach (var edit in state.edits)
            {
                state.token.ThrowIfCancellationRequested();
                state.text.AsSpan(source, edit.Start - source).CopyTo(target);
                target = target[(edit.Start - source)..];
                edit.Replacement.AsSpan().CopyTo(target);
                target = target[edit.Replacement.Length..];
                source = edit.Start + edit.Length;
            }
            state.text.AsSpan(source, state.end - source).CopyTo(target);
        });
        EditorTextSafety.Validate(output, token);

        if (!dense)
        {
            return new(edits, null);
        }
        var map = new OffsetChangeMap();
        for (var index = edits.Count - 1; index >= 0; index--)
        {
            var edit = edits[index];
            if (edit.Length > 0 || edit.Replacement.Length > 0)

            {
                map.Add(new(edit.Start, edit.Length, edit.Replacement.Length));
            }
        }
        map.Freeze();
        return new(edits, new Batch(start, length, output, map));
    }

    public void Apply(TextDocument document)
    {
        if (batch is { } change)
        {
            if (change.Map.Count != 0)

            {
                document.Replace(change.Offset, change.Length, change.Text, change.Map);
            }
            return;
        }
        using (document.RunUpdate())
        {
            for (var index = Edits.Count - 1; index >= 0; index--)
            {
                var edit = Edits[index];
                document.Replace(edit.Start, edit.Length, edit.Replacement);
            }
        }
    }
}
