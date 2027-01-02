namespace StudioX.Engine;

using System.Text.Json;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>导出工程的增量源码清单。只管理明确授权的目录，不解析或改写厂商构建入口。</summary>
public static class GraphicalSources
{
    public const string RelativePath = ".studiox/graphical-sources.json";
    private const int MaxBytes = 64 * 1024;
    private const string Error = "GRAPHICAL_SOURCES";
    private static readonly SemaphoreSlim WriteGate = new(1, 1);
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
        { "build", "Debug", "Release", "cmakefiles", "Drivers", "CMSIS", "Middlewares", "RTE", "node_modules" };

    public static bool Supports(ProjectManifest project) => GraphicalProjectAdapter.For(project) != null;

    public static async Task<GraphicalSourcesSettings> ReadAsync(string root, CancellationToken token = default) =>
        Parse(await ReadBytesAsync(root, token));

    public static Task<GraphicalSourcesPlan> PreviewAsync(string root, GraphicalSourcesSettings settings,
        CancellationToken token = default) => Task.Run(async () =>
            Scan(root, await ProjectService.ReadAsync(root, token), Normalize(settings), token), token);

    public static Task<GraphicalSourcesPlan> SaveAsync(string root, GraphicalSourcesSettings settings,
        CancellationToken token = default, Action<IReadOnlyList<ProjectFileDelta>>? onWritten = null,
        GraphicalSourcesSettings? expected = null) => Task.Run(async () =>
    {
        await WriteGate.WaitAsync(token);
        try
        {
            var project = await ProjectService.ReadAsync(root, token);
            var before = await ReadBytesAsync(root, token);
            var current = Parse(before);
            if (expected != null && !Same(current, Normalize(expected)))
            {
                throw Changed();
            }
            var plan = Scan(root, project, Normalize(settings), token);
            if (Same(current, plan.Settings))
            {
                return plan;
            }
            var after = JsonSerializer.SerializeToUtf8Bytes(plan.Settings, JsonStore.Options);
            if (after.Length > MaxBytes)
            {
                throw new StudioXException(Error, "用户源码设置超过 64 KiB。");
            }
            if (project != await ProjectService.ReadAsync(root, token))
            {
                throw Changed();
            }
            InvalidateBuild(root);
            await ReplaceAsync(root, before, after, token);
            try
            {
                onWritten?.Invoke([new(RelativePath, before, after)]);
            }
            catch
            {
                await ReplaceAsync(root, after, before, CancellationToken.None);
                throw;
            }
            return plan;
        }
        finally
        {
            WriteGate.Release();
        }
    }, token);

    /// <summary>更改用户设置或恢复厂商文件时撤销旧固件凭据，保留已生成的固件和日志。</summary>
    public static void InvalidateBuild(string root)
    {
        foreach (var path in new[] { BuildReceipt.RelativePath, BuildMemoryService.SnapshotPath })
        {
            var absolute = PathBoundary.Resolve(root, path);
            if (File.Exists(absolute))
            {
                File.Delete(absolute);
            }
        }
    }

    private static StudioXException Changed() => new("GRAPHICAL_SOURCES_CHANGED", "工程或用户源码设置已变化，请重新读取后再保存。");

    private static bool Same(GraphicalSourcesSettings a, GraphicalSourcesSettings b) =>
        a.Enabled == b.Enabled && a.Target == b.Target && a.Directories.SequenceEqual(b.Directories) &&
        a.Definitions.SequenceEqual(b.Definitions);

    private static async Task<byte[]?> ReadBytesAsync(string root, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = PathBoundary.Resolve(root, RelativePath);
        return File.Exists(path) ? await BoundedFile.ReadAllBytesAsync(path, MaxBytes, Error, token) : null;
    }

    private static GraphicalSourcesSettings Parse(byte[]? bytes)
    {
        if (bytes == null)
        {
            return GraphicalSourcesSettings.Default;
        }
        var skip = bytes is [0xef, 0xbb, 0xbf, ..] ? 3 : 0;
        return Normalize(JsonSerializer.Deserialize<GraphicalSourcesSettings>(bytes.AsSpan(skip), JsonStore.Options)
            ?? throw new StudioXException(Error, "用户源码设置为空。"));
    }

    private static async Task ReplaceAsync(string root, byte[]? before, byte[]? after, CancellationToken token)
    {
        var path = PathBoundary.Resolve(root, RelativePath);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            if (after != null)
            {
                await using var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await file.WriteAsync(after, token);
            }
            var current = await ReadBytesAsync(root, token);
            if ((current == null) != (before == null) || !current.AsSpan().SequenceEqual(before))
            {
                throw Changed();
            }
            if (after == null)
            {
                File.Delete(path);
            }
            else
            {
                File.Move(temporary, path, overwrite: before != null);
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static GraphicalSourcesSettings Normalize(GraphicalSourcesSettings settings)
    {
        if (settings.FormatVersion != 1 || settings.Directories == null || settings.Directories.Length > 64 ||
            settings.Definitions == null || settings.Definitions.Length > 128)

        {
            throw new StudioXException(Error, "仅支持格式 1，最多选择 64 个目录、128 个宏。");
        }
        var target = string.IsNullOrWhiteSpace(settings.Target) ? null : settings.Target.Trim();
        if (target != null && !Regex.IsMatch(target, @"\A[A-Za-z0-9_][A-Za-z0-9_.+-]{0,127}\z"))

        {
            throw new StudioXException(Error, "请输入 CMake 可执行目标名，或留空以使用唯一目标。");
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in settings.Definitions)
        {
            if (definition == null || definition.Length > 256 ||
                !Regex.IsMatch(definition, @"\A[A-Za-z_][A-Za-z0-9_]*(?:=(?:[A-Za-z_][A-Za-z0-9_]*|[+-]?(?:0[xX][a-fA-F0-9]+|[0-9]+)[UuLl]*))?\z") ||
                !names.Add(definition.Split('=')[0]))

            {
                throw new StudioXException(Error, "请使用不重复的宏，例如 ENABLE_LOG、BUFFER_SIZE=128 或 MODE=FAST。");
            }
        }
        var directories = settings.Directories.Select(path => (path ?? "").Trim().Replace('\\', '/').TrimEnd('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var directory in directories)
        {
            if (directory.Length is 0 or > 512 || directory.Split('/').Any(Skip))

            {
                throw new StudioXException(Error, "用户目录必须为工程内相对路径，不能包含隐藏目录、构建目录或厂商 SDK：" + directory);
            }
            CheckCharacters(directory);
        }
        return settings with
        {
            Directories = directories,
            Definitions = [.. settings.Definitions],
            Target = target
        };
    }

    private static bool Skip(string name) => name.StartsWith('.') || Excluded.Contains(name) ||
        name.StartsWith("cmake-build-", StringComparison.OrdinalIgnoreCase);

    // 生成的 CMake 仅接收普通路径，不接受列表、替换符、生成表达式或编译器响应文件语法。
    private static void CheckCharacters(string path)
    {
        if (path.Any(ch => !char.IsLetterOrDigit(ch) && ch is not (' ' or '/' or '_' or '-' or '+' or '.' or '(' or ')')))

        {
            throw new StudioXException(Error, "用户源码路径含不支持的字符：" + path);
        }
    }

    internal static GraphicalSourcesPlan Scan(string root, ProjectManifest project, GraphicalSourcesSettings settings, CancellationToken token)
    {
        if (!Supports(project))
        {
            throw new StudioXException(Error, "此工程不支持厂商用户源码目录。");
        }
        if (project.Kind == ProjectKind.Vendor && settings.Target is not (null or "firmware"))

        {
            throw new StudioXException(Error, "私有厂商工程的可执行目标固定为 firmware。");
        }
        var visited = new HashSet<string>(HostPlatform.PathComparer);
        var missing = new List<string>();
        var sources = new List<string>();
        var includes = new HashSet<string>(HostPlatform.PathComparer);
        var count = 0;
        foreach (var relative in settings.Directories)
        {
            token.ThrowIfCancellationRequested();
            var path = PathBoundary.Resolve(root, relative);
            if (File.Exists(path))
            {
                throw new StudioXException(Error, "请选择目录：" + relative);
            }
            if (!Directory.Exists(path))
            {
                missing.Add(relative);
                continue;
            }
            if (settings.Enabled)
            {
                Visit(relative);
            }
        }
        return new(settings, sources.Order(StringComparer.Ordinal).ToArray(), includes.Order(StringComparer.Ordinal).ToArray(), [.. missing]);

        void Visit(string directory)
        {
            if (!visited.Add(directory))
            {
                return;
            }
            if (visited.Count > 4096 || directory.Length > 1024 || directory.Count(c => c == '/') > 64)

            {
                throw new StudioXException(Error, "用户目录过多或层级过深，请缩小范围。");
            }
            foreach (var entry in new DirectoryInfo(PathBoundary.Resolve(root, directory)).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (++count > 20_000)
                {
                    throw new StudioXException(Error, "用户目录超过 20,000 项，请缩小范围。");
                }
                if (Skip(entry.Name))
                {
                    continue;
                }
                var path = directory + "/" + entry.Name;
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)

                {
                    throw new StudioXException(Error, "用户源码不接受目录链接或符号链接：" + path);
                }
                if (entry is DirectoryInfo)
                {
                    Visit(path);
                    continue;
                }
                var extension = entry.Extension.ToLowerInvariant();
                if (extension is ".c" or ".cpp" or ".cc" or ".cxx" or ".s")
                {
                    if (entry.Extension != extension && entry.Extension != ".S")

                    {
                        throw new StudioXException(Error, "请使用小写 C/C++ 扩展名或 .s、.S 汇编：" + path);
                    }
                    sources.Add(path);
                }
                else if (extension is ".h" or ".hpp" or ".inc" or ".hh" or ".hxx" or ".inl")
                {
                    includes.Add(directory);
                }
                else
                {
                    continue;
                }
                PathBoundary.ValidateFileName(entry.Name);
                CheckCharacters(path);
                if (sources.Count > 4096 || includes.Count > 256)

                {
                    throw new StudioXException(Error, "最多登记 4096 个用户源码和 256 个头文件目录，请缩小范围。");
                }
            }
        }
    }
}
