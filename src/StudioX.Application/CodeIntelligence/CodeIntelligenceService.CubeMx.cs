namespace StudioX.Application.CodeIntelligence;

using StudioX.Foundation;

public sealed partial class CodeIntelligenceService
{
    private sealed record ImportedAnalysis(string Directory, string File, string[] Arguments);
    private readonly Dictionary<string, ImportedAnalysis> importedCommands = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImportedAnalysis> inferredCommands = new(StringComparer.OrdinalIgnoreCase);
    private bool zephyrAnalysis;
    private string AnalysisDirectory(string path) => ImportedCommand(path)?.Directory ?? projectRoot;
    private ImportedAnalysis? ImportedCommand(string path)
    {
        if (importedCommands.TryGetValue(path, out var exact))
        {
            return exact;
        }
        if (importedCommands.Count == 0)
        {
            return null;
        }
        if (inferredCommands.TryGetValue(path, out var inferred))
        {
            return inferred;
        }
        // 头文件沿用相邻翻译单元的宏和头文件路径，不给整个工程拼一套混合参数。
        ImportedAnalysis? best = null;
        var bestStem = false;
        var bestDirectory = -1;
        var stem = Path.GetFileNameWithoutExtension(path);
        foreach (var candidate in importedCommands.Values)
        {
            var sameStem = Path.GetFileNameWithoutExtension(candidate.File).Equals(stem, StringComparison.OrdinalIgnoreCase);
            var common = CommonDirectoryLength(candidate.File, path);
            if (best is null || sameStem && !bestStem || sameStem == bestStem && common > bestDirectory)
            {
                best = candidate;
                bestStem = sameStem;
                bestDirectory = common;
            }
        }
        var source = best!;
        var arguments = source.Arguments.Select(arg => arg.Equals(source.File, StringComparison.OrdinalIgnoreCase) ? path : arg).ToArray();
        if (espressifAnalysis)
        {
            // 新建 C++ 文件不能沿用相邻 C 翻译单元的 C 标准；实际构建数据库中的命令不改动。
            arguments = arguments.Select(argument => argument.StartsWith("-std=", StringComparison.Ordinal)
                ? IsCpp(path) && !argument.Contains("++", StringComparison.Ordinal) ? "-std=gnu++17"
                    : !IsCpp(path) && argument.Contains("++", StringComparison.Ordinal) ? "-std=gnu17" : argument
                : argument).ToArray();
        }
        // 标准和 ABI 保留原工程设置，只纠正新打开文件的语言。
        inferred = source with
        {
            File = path,
            Arguments = [arguments[0], "-x", IsCpp(path) ? "c++" : "c", .. arguments.Skip(1)]
        };
        // 只缓存当前数据库的少量打开文件；工程重载清空，不能沿用旧分支的宏与包含路径。
        if (inferredCommands.Count >= 1024)
        {
            inferredCommands.Clear();
        }
        inferredCommands[path] = inferred;
        return inferred;
    }
    private static int CommonDirectoryLength(string left, string right)
    {
        var a = Path.GetDirectoryName(left)!;
        var b = Path.GetDirectoryName(right)!;
        var length = 0;
        while (length < Math.Min(a.Length, b.Length) && char.ToUpperInvariant(a[length]) == char.ToUpperInvariant(b[length]))
        {
            length++;
        }
        return length;
    }

    private void AddImportedCommand(string directory, string path, string[] original, EspressifAnalysisProfile? profile)
    {
        if (profile != null)
        {
            var arguments = profile.Translate(original, directory, path, Path.Combine(runtimeDirectory, "languages", "clangd", "bin", "clang.exe"));
            importedCommands.TryAdd(path, new(directory, path, arguments));
            return;
        }
        var args = new List<string> { Path.Combine(runtimeDirectory, "languages/clangd/bin/clang.exe") };
        for (var i = 1; i < original.Length; i++)
        {
            var argument = original[i];
            if (argument is "-o" or "-MF" or "-MT" or "-MQ")
            {
                i++;
                continue;
            }
            if (argument is "-c" or "-MD" or "-MMD" or "-MP" or "-fstack-usage" or "-fcyclomatic-complexity" or "-fno-tree-loop-distribute-patterns" ||
                argument.StartsWith("--specs=", StringComparison.Ordinal))
            {
                continue;
            }
            if (zephyrAnalysis && (argument is "-fno-printf-return-value" or "-fno-reorder-functions" or "-fno-defer-pop" or "-mfp16-format=ieee" ||
                argument.StartsWith("--param=", StringComparison.Ordinal) || argument.StartsWith("-specs=", StringComparison.Ordinal)))
            {
                // GCC 的优化开关和 specs 不属于语言语义；Zephyr 宏、ABI 与实际包含目录继续保留。
                continue;
            }
            if (!argument.StartsWith('-') && Path.GetFullPath(argument, directory).Equals(path, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            // 与器件模板的语言兼容规则一致；厂商 XW 扩展仅在实际 GCC 构建中保留。
            args.Add(argument == "-march=rv32imac_xw" ? "-march=rv32imac_zicsr" : argument);
        }
        args.AddRange(flags);
        args.Add(path);
        importedCommands.TryAdd(path, new(directory, path, args.ToArray()));
    }

    private async Task<Dictionary<string, object>> CreateImportedDatabaseAsync(string cache, CancellationToken token)
    {
        if (importedCommands.Count == 0)

        {
            throw new StudioXException("LANGUAGE_DATABASE_EMPTY", "编译数据库没有 C/C++ 源文件。");
        }
        await PublishAnalysisDatabaseAsync(cache, importedCommands.Values.Select(item => new
        {
            directory = item.Directory,
            file = item.File,
            arguments = item.Arguments
        }).ToArray(), token).ConfigureAwait(false);
        return importedCommands.ToDictionary(pair => pair.Key, pair => (object)new { workingDirectory = pair.Value.Directory, compilationCommand = pair.Value.Arguments }, StringComparer.OrdinalIgnoreCase);
    }

    // CMake 在 Windows 导出的 command 使用双引号和反斜线转义；仅拆分参数，不交给 shell 执行。
    internal static string[] SplitCMakeCommand(string command) => CMakeCommandLine.Split(command);
}
