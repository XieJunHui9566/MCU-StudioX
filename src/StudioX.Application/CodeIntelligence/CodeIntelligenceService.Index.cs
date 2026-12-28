namespace StudioX.Application.CodeIntelligence;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using StudioX.Foundation;

public sealed partial class CodeIntelligenceService
{
    // 仅记录本次自动发现实际访问的目录与选入的翻译单元，沿用遍历时的 10000 / 5000 上限。
    // 删除和移动到达时旧路径已不存在，不能按扩展名猜测它原来是目录还是文件。
    private sealed class NavigationInputs
    {
        public HashSet<string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Contains(string path) => Directories.Contains(path) || Sources.Contains(path);
    }
    private NavigationInputs? navigationInputs;
    private const int MaximumSourceBytes = 4 * 1024 * 1024;
    private static bool IsNavigationSource(string name) => Path.GetExtension(name).ToLowerInvariant() is ".ino" or ".c" or ".cpp" or ".cc" or ".cxx";
    private static bool IsNavigationDirectory(string name, string relative) =>
        !name.StartsWith('.') && name.ToLowerInvariant() is not ("build" or "out" or "bin" or "obj" or "node_modules") &&
        !name.StartsWith("cmake-build-", StringComparison.OrdinalIgnoreCase) && !relative.Equals("device/templates", StringComparison.OrdinalIgnoreCase);

    private static bool IsCpp(string path) => Path.GetExtension(path).ToLowerInvariant() is ".ino" or ".cpp" or ".cc" or ".cxx" or ".hpp" or ".hh" or ".hxx";
    private string[] AnalysisCommand(string path) => ImportedCommand(path)?.Arguments ?? new[]
    {
        Path.Combine(runtimeDirectory, "languages", "clangd", "bin", "clang.exe"),
        "-x", IsCpp(path) ? "c++" : "c", IsCpp(path) ? "-std=c++17" : "-std=c17"
    }.Concat(flags).Concat(mx251SourceDefines.GetValueOrDefault(Path.GetFullPath(path), [])).Append(path).ToArray();

    private async Task<Dictionary<string, object>> CreateNavigationDatabaseAsync(string cache, CancellationToken token)
    {
        // 只供语言服务建立跨文件索引，不作为构建配置，不运行编译器。
        // 数据库与索引都位于用户缓存中，避免在工程中生成绝对路径或索引文件。
        var entries = new List<object>();
        var commands = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var directories = new Stack<string>();
        directories.Push("");
        var files = new ProjectFileService();
        var discovered = new NavigationInputs();
        var visited = 0;
        while (directories.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            if (++visited > 10000 || entries.Count >= 5000)
            {
                log.Enqueue("工程较大，自动索引已达到范围上限；其他文件打开后仍可分析。");
                break;
            }
            discovered.Directories.Add(directory);
            foreach (var item in files.Enumerate(projectRoot, directory, token))
            {
                token.ThrowIfCancellationRequested();
                if (entries.Count >= 5000)
                {
                    log.Enqueue("自动索引已达到 5000 个源文件上限。");
                    directories.Clear();
                    break;
                }
                if (item.IsLink)
                {
                    continue;
                }
                if (item.IsDirectory)
                {
                    if (IsNavigationDirectory(item.Name, item.RelativePath))
                    {
                        directories.Push(item.RelativePath);
                    }
                    continue;
                }
                if (!IsNavigationSource(item.Name))
                {
                    continue;
                }
                var path = PathBoundary.Resolve(projectRoot, item.RelativePath);
                if (new FileInfo(path).Length > MaximumSourceBytes)
                {
                    continue;
                }
                var arguments = AnalysisCommand(path);
                discovered.Sources.Add(item.RelativePath);
                entries.Add(new
                {
                    directory = projectRoot,
                    file = path,
                    arguments
                });
                commands[path] = new
                {
                    workingDirectory = projectRoot,
                    compilationCommand = arguments
                };
            }
        }
        await PublishAnalysisDatabaseAsync(cache, entries, token).ConfigureAwait(false);
        navigationInputs = discovered;
        return commands;
    }

    // 随包 clangd 的编译数据库读取器分别编码 JSON 中转义的高、低代理项，扩展汉字会变成两个无效字符。
    // 仅完整代理对使用原始 UTF-8，反斜杠、引号等仍由标准 JSON 编码器转义。
    private sealed class ClangdStringConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            int start = 0;
            StringBuilder? encoded = null;
            for (var i = value.AsSpan().IndexOfAnyInRange('\uD800', '\uDBFF'); i >= 0 && i < value.Length - 1; i++)
            {
                if (!char.IsSurrogatePair(value, i))
                {
                    continue;
                }
                encoded ??= new StringBuilder(value.Length + 2).Append('"');
                encoded.Append(JsonEncodedText.Encode(value.AsSpan(start, i - start)).Value).Append(value, i, 2);
                start = i + 2;
                i++;
            }
            if (encoded is null)
            {
                writer.WriteStringValue(value);
            }
            else
            {
                writer.WriteRawValue(encoded.Append(JsonEncodedText.Encode(value.AsSpan(start)).Value).Append('"').ToString());
            }
        }
    }

    private static readonly JsonSerializerOptions ClangdJson = new(JsonStore.Options) { Converters = { new ClangdStringConverter() } };

    private static async Task PublishAnalysisDatabaseAsync<T>(string cache, T entries, CancellationToken token)
    {
        var path = PathBoundary.Resolve(cache, "compile_commands.json");
        if (new FileInfo(path) is { Exists: true, Length: > 0 and <= 64 * 1024 * 1024 })
        {
            // 仅跳过与本次实际输出逐字节等价的私有副本。流式比较避免另存整套 SDK 的参数；
            // 不能只依赖时间戳，响应文件、迁移后的绝对目录和损坏的缓存都必须反映到新会话。
            using var digest = SHA256.Create();
            await using var sink = new CryptoStream(Stream.Null, digest, CryptoStreamMode.Write, leaveOpen: true);
            await JsonSerializer.SerializeAsync(sink, entries, ClangdJson, token).ConfigureAwait(false);
            await sink.FlushFinalBlockAsync(token).ConfigureAwait(false);
            await using var current = File.OpenRead(path);
            if ((await SHA256.HashDataAsync(current, token).ConfigureAwait(false)).AsSpan().SequenceEqual(digest.Hash))

            {
                return;
            }
        }
        await JsonStore.WriteAsync(path, entries, token, ClangdJson).ConfigureAwait(false);
    }
}
