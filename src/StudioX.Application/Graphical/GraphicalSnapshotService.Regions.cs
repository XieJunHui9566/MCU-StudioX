namespace StudioX.Application;

using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

public sealed partial class GraphicalSnapshotService
{
    private sealed record Decoded(Encoding Encoding, string Text);

    // 与编辑器一致，无 BOM 不猜本地代码页。不能安全解码时仍可按原始字节整文件恢复。
    private static Decoded? Decode(byte[] bytes, CancellationToken token)
    {
        Encoding encoding = bytes switch
        {
            [0xef, 0xbb, 0xbf, ..] => new UTF8Encoding(true, true),
            [0xff, 0xfe, ..] => new UnicodeEncoding(false, true, true),
            [0xfe, 0xff, ..] => new UnicodeEncoding(true, true, true),
            _ => new UTF8Encoding(false, true)
        };
        try
        {
            var text = encoding.GetString(bytes.AsSpan(encoding.Preamble.Length));
            EditorTextSafety.Validate(text, token);
            return new(encoding, text);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or StudioXException)
        {
            return null;
        }
    }

    // CubeMX、AT32 的 begin 在名称之前，GD32 将名称写在方括号中。只认完整独立的标记行。
    [GeneratedRegex(@"^/\*\s*(?:add\s+)?user\s+code\s+(?:(?<which>begin|end)\s+(?<name>.+?)|\[(?<name>[^\]]+)\]\s+(?<which>begin|end))\s*\*/$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex Marker();

    private sealed record Region(int Start, int End, string Text);
    private sealed record Regions(Dictionary<string, Region> Values, bool Invalid);

    private static Regions Parse(string? text, CancellationToken token)
    {
        var result = new Dictionary<string, Region>(StringComparer.Ordinal);
        if (text == null || !text.Contains("user", StringComparison.OrdinalIgnoreCase))
        {
            return new(result, false);
        }
        string? pending = null;
        var body = 0;
        for (var start = 0; start < text.Length;)
        {
            token.ThrowIfCancellationRequested();
            var length = text.AsSpan(start).IndexOfAny('\r', '\n');
            var end = length < 0 ? text.Length : start + length;
            var next = end;
            if (next < text.Length && text[next] == '\r')
            {
                next++;
            }
            if (next < text.Length && text[next] == '\n')
            {
                next++;
            }
            var line = text.AsSpan(start, end - start).Trim();
            if (line.StartsWith("/*") && line.Contains("user", StringComparison.OrdinalIgnoreCase) &&
                Marker().Match(line.ToString()) is { Success: true } marker)
            {
                var name = marker.Groups["name"].Value.Trim();
                if (name.Length is 0 or > 256 || result.Count >= 4096)
                {
                    return new(result, true);
                }
                if (marker.Groups["which"].Value.Equals("begin", StringComparison.OrdinalIgnoreCase))
                {
                    if (pending != null || result.ContainsKey(name))
                    {
                        return new(result, true);
                    }
                    pending = name;
                    body = next;
                }
                else
                {
                    if (name != pending)
                    {
                        return new(result, true);
                    }
                    result.Add(name, new(body, start, text[body..start]));
                    pending = null;
                }
            }
            start = next;
        }
        return new(result, pending != null);
    }

    private static bool Same(Region a, Region b) => a.Text.ReplaceLineEndings("\n") == b.Text.ReplaceLineEndings("\n");

    private static GraphicalSnapshotReport Compare(Snapshot snapshot, Image current, CancellationToken token)
    {
        var changes = new List<GraphicalSnapshotChange>();
        var warnings = snapshot.Image.Warnings.Union(current.Warnings).ToList();
        var preserved = 0;
        var atRisk = 0;
        void Warn(string text)
        {
            if (warnings.Count < 48)
            {
                warnings.Add(text);
            }
            else if (warnings.Count == 48)
            {
                warnings.Add("另有警告未列出，请逐文件核对。");
            }
        }
        foreach (var (path, before) in snapshot.Image.Files)
        {
            token.ThrowIfCancellationRequested();
            current.Files.TryGetValue(path, out var after);
            var unchanged = after != null && before.AsSpan().SequenceEqual(after);
            var baseline = Decode(before, token);
            var disk = unchanged ? baseline : after == null ? null : Decode(after, token);
            if (baseline == null || after != null && disk == null)

            {
                Warn(path + " 无法安全解码，只支持原始字节整文件恢复。");
            }
            var old = Parse(baseline?.Text, token);
            var now = unchanged ? old : Parse(disk?.Text, token);
            if (old.Invalid || now.Invalid)
            {
                Warn(path + " 的用户区标记重复、嵌套或未配对，请手动核对。");
            }
            var kept = 0;
            var risk = 0;
            var regions = new List<string>();
            foreach (var (name, region) in old.Values)
            {
                if (string.IsNullOrWhiteSpace(region.Text))
                {
                    continue;
                }
                if (!old.Invalid && !now.Invalid && now.Values.TryGetValue(name, out var found))
                {
                    if (Same(region, found))
                    {
                        kept++;
                        continue;
                    }
                    regions.Add(name);
                }
                risk++;
            }
            preserved += kept;
            atRisk += risk;
            if (!unchanged)

            {
                changes.Add(new(path, after == null ? "删除" : "修改", kept, risk, regions));
            }
        }
        foreach (var path in current.Files.Keys.Except(snapshot.Image.Files.Keys, HostPlatform.PathComparer))

        {
            changes.Add(new(path, "新增", 0, 0, []));
        }
        return new(snapshot.Id, snapshot.Image.Created, snapshot.Image.Files.Count, preserved, atRisk, warnings,
            changes.OrderByDescending(c => c.AtRisk).ThenBy(c => c.Path, HostPlatform.PathComparer).ToArray())
        {
            Git = snapshot.Image.Git
        };
    }

    private static string RestoreRegion(string baseline, string current, string name, CancellationToken token)
    {
        var old = Parse(baseline, token);
        var now = Parse(current, token);
        if (old.Invalid || now.Invalid || !old.Values.TryGetValue(name, out var original) ||
            !now.Values.TryGetValue(name, out var target) || string.IsNullOrWhiteSpace(original.Text))

        {
            throw new StudioXException(Error, "没有可唯一定位的原始用户区，请检查标记或选择整文件预览。");
        }
        var lineBreak = current.AsSpan(0, target.Start).EndsWith("\r\n") ? "\r\n" : current[target.Start - 1].ToString();
        return current[..target.Start] + original.Text.ReplaceLineEndings(lineBreak) + current[target.End..];
    }
}
