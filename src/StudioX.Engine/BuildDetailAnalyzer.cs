namespace StudioX.Engine;

using System.Globalization;
using System.Text.RegularExpressions;

public static partial class BuildDetailAnalyzer
{
    [GeneratedRegex(@"^\s+(\.(?:text|rodata|data|bss|sdata|sbss)(?:\.[\w.$]+)?)\s*(.*)$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Section();

    [GeneratedRegex(@"^\s*0x[0-9a-fA-F]+\s+0x([0-9a-fA-F]+)\s+(.+(?:\.o|\.obj|\.a\([^)]*\)))\s*$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Allocation();

    public static IReadOnlyList<BuildContribution> ParseMap(string text)
    {
        if (text.Length > 128 * 1024 * 1024)
        {
            throw new InvalidDataException("MAP 超过 128 MiB。");
        }
        using var input = new StringReader(text);
        return ParseMap(input, default);
    }

    internal static IReadOnlyList<BuildContribution> ParseMap(TextReader input, CancellationToken token)
    {
        var rows = new Dictionary<(string Kind, string Name, string File), long>();
        string? pending = null;
        var allocated = false;
        while (input.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (!allocated)
            {
                allocated = line.AsSpan().Trim().SequenceEqual("Linker script and memory map");
                continue;
            }
            // 链接器的地址说明行远多于节标题；没有待匹配的节时跳过说明行。
            var title = line.AsSpan().TrimStart().StartsWith(".");
            if (!title && pending is null)
            {
                continue;
            }
            var section = title ? Section().Match(line) : Match.Empty;
            var body = line;
            if (section.Success)
            {
                pending = section.Groups[1].Value;
                body = section.Groups[2].Value;
            }
            if (pending is null)
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(body))
            {
                continue;
            }
            var value = Allocation().Match(body);
            if (!value.Success)
            {
                pending = null;
                continue;
            }
            var size = long.Parse(value.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var file = value.Groups[2].Value.Trim().Replace('\\', '/');
            var separator = pending.IndexOf('.', 1);
            var kind = separator < 0 ? pending[1..] : pending[1..separator];
            var name = separator >= 0 ? pending[(separator + 1)..] : pending;
            if (size > 0)
            {
                var key = (kind, name, file);
                rows[key] = checked(rows.GetValueOrDefault(key) + size);
            }
            pending = null;
        }
        return rows.OrderByDescending(row => row.Value)
            .Select(row => new BuildContribution(row.Key.Kind, row.Key.Name, row.Key.File, row.Value)).ToArray();
    }

    public static IReadOnlyList<CompilationTiming> ParseNinjaLog(string text)
    {
        if (text.Length > 32 * 1024 * 1024)
        {
            throw new InvalidDataException("Ninja 日志超过 32 MiB。");
        }
        using var input = new StringReader(text);
        return ParseNinjaLog(input, default);
    }

    internal static IReadOnlyList<CompilationTiming> ParseNinjaLog(TextReader input, CancellationToken token)
    {
        var rows = new Dictionary<string, CompilationTiming>(StringComparer.Ordinal);
        Span<Range> parts = stackalloc Range[6];
        while (input.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            var text = line.AsSpan();
            if (text.Split(parts, '\t') != 5 || !long.TryParse(text[parts[0]], out var start) ||
                !long.TryParse(text[parts[1]], out var end) || start < 0 || end < start)
            {
                continue;
            }
            var file = text[parts[3]];
            if (!file.EndsWith(".o", StringComparison.Ordinal) && !file.EndsWith(".obj", StringComparison.Ordinal))
            {
                continue;
            }
            var path = file.ToString();
            rows[path] = new(path, end - start);
        }
        return rows.Values.OrderByDescending(r => r.Milliseconds).Take(100).ToArray();
    }
}
