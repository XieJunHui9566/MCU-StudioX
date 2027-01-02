namespace StudioX.Application;

using System.Text;
using StudioX.Application.Editing;
using StudioX.Foundation;

public static partial class GraphicalHardwareService
{
    private static readonly HashSet<string> Libraries = new(["Drivers", "Middlewares", "libraries", "firmware",
        "CMSIS", "sdk", "Debug", "Release", "Objects", "Listings", "lvgl"], Insensitive);

    private static async Task LocateAsync(string root, IEnumerable<Entry> resources, List<string> warnings, CancellationToken token)
    {
        var symbols = new Dictionary<string, List<Entry>>(Insensitive);
        foreach (var resource in resources)
        {
            foreach (var symbol in resource.Symbols)
            {
                if (!symbols.TryGetValue(symbol, out var matches))
                {
                    symbols[symbol] = matches = [];
                }
                matches.Add(resource);
            }
        }
        var paths = new Queue<DirectoryInfo>();
        paths.Enqueue(new DirectoryInfo(root));
        var remaining = 16 * 1024 * 1024;
        var skipped = 0;
        var count = 0;
        while (paths.TryDequeue(out var directory))
        {
            try
            {
                if (directory.FullName != root)

                {
                    _ = PathBoundary.Resolve(root, Path.GetRelativePath(root, directory.FullName).Replace('\\', '/'));
                }
                foreach (var node in directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (++count > 8000 || remaining <= 0)
                    {
                        warnings.Add("已达到扫描上限，部分源码位置可能未列出。");
                        return;
                    }
                    if ((node.Attributes & FileAttributes.ReparsePoint) != 0 || node.Name.StartsWith('.'))
                    {
                        continue;
                    }
                    if (node is DirectoryInfo folder)
                    {
                        if (!ProjectChangePolicy.ExcludesDirectory(node.Name) && !Libraries.Contains(node.Name))
                        {
                            paths.Enqueue(folder);
                        }
                        continue;
                    }
                    if (node.Extension.ToLowerInvariant() is not (".c" or ".h" or ".cpp" or ".hpp" or ".cc" or ".cxx"))
                    {
                        continue;
                    }
                    var file = (FileInfo)node;
                    if (file.Length > Math.Min(remaining, 1024 * 1024))
                    {
                        skipped++;
                        continue;
                    }
                    var relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
                    var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, relative),
                        Math.Min(remaining, 1024 * 1024), "GRAPHICAL_SOURCE", token);
                    remaining -= bytes.Length;
                    ScanSource(relative, Encoding.UTF8.GetString(bytes), symbols, token);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or StudioXException)
            {
                if (warnings.Count < 6)
                {
                    warnings.Add("部分源码暂时无法核对。" + error.Message);
                }
            }
        }
        if (skipped > 0)
        {
            warnings.Add($"跳过 {skipped} 个超出读取上限的源文件。");
        }
    }

    // 只记录完整标识符。跳过 C 注释及字符串，防止失效的示例代码被列成仍在使用的外设。
    private static void ScanSource(string path, string text, Dictionary<string, List<Entry>> symbols, CancellationToken token)
    {
        var lookup = symbols.GetAlternateLookup<ReadOnlySpan<char>>();
        var line = 0;
        var comment = false;
        var quote = '\0';
        var pins = new List<(string Number, string Symbol)>();
        var assignment = new List<(string Number, string Symbol, int Line)>();
        var startLine = 0;
        var collecting = false;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } source)
        {
            token.ThrowIfCancellationRequested();
            line++;
            string? port = null;
            pins.Clear();
            var initializes = false;
            var hasStruct = false;
            if (line - startLine > 16)
            {
                assignment.Clear();
                collecting = false;
            }
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                var next = i + 1 < source.Length ? source[i + 1] : '\0';
                if (comment)
                {
                    if (c == '*' && next == '/')
                    {
                        comment = false;
                        i++;
                    }
                    continue;
                }
                if (quote != '\0')
                {
                    if (c == '\\')
                    {
                        i++;
                    }
                    else if (c == quote)
                    {
                        quote = '\0';
                    }
                    continue;
                }
                if (c == '/' && next == '/')
                {
                    break;
                }
                if (c == '/' && next == '*')
                {
                    comment = true;
                    i++;
                    continue;
                }
                if (c is '"' or '\'')
                {
                    quote = c;
                    continue;
                }
                if (c is '{' or '}')
                {
                    assignment.Clear();
                    collecting = false;
                }
                if (c == ';')
                {
                    collecting = false;
                }
                if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                {
                    continue;
                }
                var start = i;
                while (i + 1 < source.Length && (char.IsAsciiLetterOrDigit(source[i + 1]) || source[i + 1] == '_'))
                {
                    i++;
                }
                var word = source.AsSpan(start, i - start + 1);
                if (word.Length > 96)
                {
                    continue;
                }
                if (lookup.TryGetValue(word, out var matches))
                {
                    AddMatches(matches, path, line, word);
                }
                if (word.SequenceEqual("GPIO_InitStruct"))
                {
                    hasStruct = true;
                    if (source.AsSpan(i + 1).TrimStart().StartsWith(".Pin"))
                    {
                        assignment.Clear();
                        startLine = line;
                        collecting = true;
                    }
                }
                if (word.SequenceEqual("HAL_GPIO_Init"))
                {
                    initializes = true;
                }
                if (word.Length == 5 && word.StartsWith("GPIO") && word[4] is >= 'A' and <= 'Z')

                {
                    port = port == null ? "P" + word[4] : "";
                }
                else if (word.StartsWith("GPIO_PIN_") || word.StartsWith("GPIO_PINS_"))
                {
                    var number = word[(word.LastIndexOf('_') + 1)..];
                    if (number.Length is 1 or 2 && char.IsAsciiDigit(number[0]) && pins.Count < 16)
                    {
                        var pair = (Number: number.ToString(), Symbol: word.ToString());
                        pins.Add(pair);
                        if (collecting && assignment.Count < 16)
                        {
                            assignment.Add((pair.Number, pair.Symbol, line));
                        }
                    }
                }
            }
            if (!source.EndsWith('\\'))
            {
                quote = '\0';
            }
            // CubeMX 通常先给 GPIO_InitStruct.Pin 赋一组位掩码，再在 HAL_GPIO_Init 传入端口。
            // 仅在同一代码块、同一结构体、距离有限时关联，导航到实际位掩码所在行。
            if (initializes && hasStruct)
            {
                if (port?.Length == 2)

                {
                    foreach (var (number, symbol, origin) in assignment)

                    {
                        if (symbols.TryGetValue(port + number, out var assigned))
                        {
                            AddMatches(assigned, path, origin, symbol);
                        }
                    }
                }
                assignment.Clear();
            }
            // 只有本行端口唯一才关联引脚号，避免把 PB9 的操作误归给 PA9。
            if (port?.Length != 2)
            {
                continue;
            }
            foreach (var (number, symbol) in pins)

            {
                if (symbols.TryGetValue(port + number, out var matches))
                {
                    AddMatches(matches, path, line, symbol);
                }
            }
        }
    }

    private static void AddMatches(List<Entry> matches, string path, int line, ReadOnlySpan<char> symbol)
    {
        foreach (var resource in matches)
        {
            if (resource.Locations.Count >= MaximumLocations ||
                resource.Locations.LastOrDefault() is { } last && last.Path == path && last.Line == line)
            {
                continue;
            }
            resource.Locations.Add(new(path, line, symbol.ToString()));
        }
    }
}
