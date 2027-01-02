namespace StudioX.Engine;

using System.Text.Json;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>只用于打开工程的语言服务。记录放在用户数据目录，工程内的编译数据库不能自行声明可信。</summary>
internal sealed record CubeMxEditorCache(string Root, string Parent, string Source, string Supplemental, string Toolset, string Fingerprint)
{
    private sealed record Entry(int Version, CubeMxEditorCache Inputs, string Outputs);

    private string Index => PathBoundary.Resolve(Parent, "editor-index.json");

    internal async Task<bool> MatchesAsync(CancellationToken token)
    {
        try
        {
            if (!File.Exists(Index))
            {
                return false;
            }
            var entry = await JsonStore.ReadBoundedAsync<Entry>(Index, 64 * 1024, "CUBEMX_EDITOR_INDEX", token);
            return entry is { Version: 1 } && entry.Inputs == this && entry.Outputs == Outputs(token);
        }
        catch (Exception error) when (OptionalFailure(error))
        {
            return false;
        }
    }

    private string Outputs(CancellationToken token)
    {
        // 私有构建目录的缓存和 IDE 标识在失败时撤销。语言服务读取的是已映回原目录的数据库。
        var execution = CubeMxBuildWorkspace.RequiresMirror(Root) ? PathBoundary.Resolve(Parent, "project files") : Root;
        return SourceFingerprint.Compute([
            ("database", PathBoundary.Resolve(Root, ".build/compile_commands.json")),
            ("identity", PathBoundary.Resolve(execution, ".build/studiox-runtime.json")),
            ("cmake", PathBoundary.Resolve(execution, ".build/CMakeCache.txt")),
            ("ninja", PathBoundary.Resolve(execution, ".build/build.ninja"))
        ], token);
    }

    internal async Task RememberAsync(string execution, CancellationToken token)
    {
        try
        {
            if (!await HasLocalInputsAsync(execution, token))
            {
                return;
            }
            var entry = new Entry(1, this, Outputs(token));
            await JsonStore.WriteAsync(Index, entry, token);
        }
        catch (Exception error) when (OptionalFailure(error))
        {
            // 仅影响下次打开。保留本次真实工具诊断及成功的配置结果。
        }
    }

    private static bool OptionalFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or StudioXException or ArgumentException
            or InvalidOperationException or KeyNotFoundException;

    // 只有实际读取的配置脚本均属于工程或已校验工具链才复用。外部依赖、动态环境和未知格式回退。
    private async Task<bool> HasLocalInputsAsync(string execution, CancellationToken token)
    {
        var reply = PathBoundary.Resolve(execution, ".build/.cmake/api/v1/reply");
        var index = new DirectoryInfo(reply).EnumerateFiles("index-*.json").MaxBy(f => f.LastWriteTimeUtc);
        if (index == null)
        {
            return false;
        }
        using var metadata = await ReadReply(index.Name);
        if (!metadata.RootElement.GetProperty("reply").GetProperty("client-studiox").TryGetProperty("cmakeFiles-v1", out var answer) ||
            !answer.TryGetProperty("jsonFile", out var json) || json.GetString() is not { } file)
        {
            return false;
        }
        using var inputs = await ReadReply(file);
        var visited = new HashSet<string>(HostPlatform.PathComparer);
        foreach (var item in inputs.RootElement.GetProperty("inputs").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (item.TryGetProperty("isGenerated", out var generated) && generated.GetBoolean())
            {
                continue;
            }
            var path = Path.GetFullPath(item.GetProperty("path").GetString()!, execution);
            if (path.StartsWith(Toolset + Path.DirectorySeparatorChar, HostPlatform.PathComparison))
            {
                continue;
            }
            var relative = Path.GetRelativePath(execution, path).Replace('\\', '/');
            if (relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative) ||
                relative.Split('/').Any(part => part is ".build" or "build" or "Build" or ".git" or ".studiox" or "Debug" or "Release" ||
                    part.StartsWith("cmake-build-", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
            if (visited.Add(path) && !await StableScript(PathBoundary.Resolve(execution, relative), token))
            {
                return false;
            }
        }
        foreach (var name in new[] { "CMakePresets.json", "CMakeUserPresets.json" })
        {
            var preset = PathBoundary.Resolve(Root, name);
            if (File.Exists(preset) && !await StableScript(preset, token))
            {
                return false;
            }
        }
        return true;

        async Task<JsonDocument> ReadReply(string name) =>
            JsonDocument.Parse(await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(reply, name),
                4 * 1024 * 1024, "CUBEMX_EDITOR_INPUTS", token));
    }

    private static async Task<bool> StableScript(string path, CancellationToken token)
    {
        if (new FileInfo(path).Length > 2 * 1024 * 1024)
        {
            return false;
        }
        var text = await File.ReadAllTextAsync(path, token);
        // 保留常见的多行本地源码通配符。跨目录、绝对路径及变量展开无法仅靠工程内容证明不变。
        return !Regex.IsMatch(text,
            """\$p?env\{|"(?:include|environment)"\s*:|\b(?:EXISTS|IS_DIRECTORY|IS_NEWER_THAN|OPTIONAL)\b|""" +
            """\b(?:execute_process|find_package|find_file|find_program|find_library|find_path|configure_file)\s*\(|""" +
            """\bfile\s*\(\s*(?:READ|STRINGS|TIMESTAMP|DOWNLOAD|GLOB(?:_RECURSE)?\s+[^)]*(?:\.\.[/\\]|[\s":][/\\]|\$))""",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }
}
