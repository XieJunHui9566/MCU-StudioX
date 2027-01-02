namespace StudioX.Engine.Arduino;

using StudioX.Foundation;

/// <summary>检查 AVR 草图直接引用的文件。此检查不展开宏，不能替代进程级读取隔离。</summary>
internal static class ArduinoAvrInputs
{
    internal static async Task CheckAsync(string sketch, CancellationToken token)
    {
        foreach (var relative in ProjectSourceSnapshot.Files(sketch, token: token))
        {
            if (Path.GetExtension(relative).ToLowerInvariant() is not
                (".ino" or ".pde" or ".c" or ".cc" or ".cpp" or ".cxx" or ".s" or ".h" or ".hpp" or ".hh" or ".inc" or ".inl"))

            {
                continue;
            }
            var lineNumber = 0;
            using var source = File.OpenText(PathBoundary.Resolve(sketch, relative));
            while (await source.ReadLineAsync(token) is { } line)
            {
                lineNumber++;
                if (Outside(line, relative))

                {
                    throw new StudioXException("ARDUINO_INPUT", $"{relative} 第 {lineNumber} 行直接引用了草图外部路径。请将文件放入工程，或使用工程锁定的 Arduino 库。");
                }
            }
        }
    }

    private static bool Outside(ReadOnlySpan<char> line, string relative)
    {
        line = line.TrimStart();
        var assembly = line.StartsWith(".");
        if (!assembly && !line.StartsWith("#"))
        {
            return false;
        }
        line = line[1..].TrimStart();
        var end = 0;
        while (end < line.Length && (char.IsAsciiLetter(line[end]) || line[end] == '_'))
        {
            end++;
        }
        var directive = line[..end];
        if (assembly ? directive is not ("include" or "incbin") : directive is not ("include" or "include_next" or "import"))

        {
            return false;
        }
        line = line[end..].TrimStart();
        if (line.IsEmpty || line[0] is not ('"' or '<'))
        {
            return false;
        }
        var close = line[1..].IndexOf(line[0] == '"' ? '"' : '>');
        if (close <= 0)
        {
            return false;
        }
        var name = line.Slice(1, close);
        if (name[0] is '/' or '\\' || name.Contains(':'))
        {
            return true;
        }
        // 引号头文件可相对当前源文件引用工程内上级目录。汇编器的路径相对作业工作目录。
        var depth = assembly ? 0 : relative.Count(c => c == '/');
        foreach (var range in name.SplitAny("/\\"))
        {
            var part = name[range];
            if (part is "" or ".")
            {
                continue;
            }
            if (part is "..")
            {
                if (--depth < 0)
                {
                    return true;
                }
            }
            else
            {
                depth++;
            }
        }
        return false;
    }
}
