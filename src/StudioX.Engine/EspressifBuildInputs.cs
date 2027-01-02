namespace StudioX.Engine;

using System.Text;
using System.Text.Json;
using StudioX.Foundation;

/// <summary>构建凭据只覆盖工程和已锁定工具；外部组件、头文件与库须先复制到工程。</summary>
internal static class EspressifBuildInputs
{
    internal static async Task ValidateConfigurationAsync(string root, ResolvedToolset tools, EspressifProjectSettings sdk, CancellationToken token)
    {
        var build = PathBoundary.Resolve(root, ".build");
        var boundary = new InputBoundary(root, tools.RootDirectory);
        _ = await CMakeFileApi.ExecutablesAsync(build, EspressifXtensaBinding.Compilers(tools, sdk), token);
        using var description = await ReadAsync(PathBoundary.Resolve(build, "project_description.json"), token);
        foreach (var field in new[] { "config_file", "config_defaults", "build_component_paths" })
        {
            if (!description.RootElement.TryGetProperty(field, out var paths))
            {
                continue;
            }
            var values = paths.ValueKind == JsonValueKind.Array ? paths.EnumerateArray().Select(item => item.GetString())
                : (paths.GetString() ?? "").Split(';');
            foreach (var path in values.Where(path => !string.IsNullOrWhiteSpace(path)))
            {
                boundary.Allowed(path!, root);
            }
        }
        var reply = PathBoundary.Resolve(build, ".cmake/api/v1/reply");
        var index = new DirectoryInfo(reply).EnumerateFiles("index-*.json").MaxBy(file => file.LastWriteTimeUtc)
            ?? throw new StudioXException("ESPRESSIF_INPUTS", "原生构建未提供输入目录描述。");
        using var indexJson = await ReadAsync(index.FullName, token);
        var response = indexJson.RootElement.GetProperty("reply").GetProperty("client-studiox");
        using var model = await ReadAsync(PathBoundary.Resolve(reply, response.GetProperty("codemodel-v2").GetProperty("jsonFile").GetString()!), token);
        foreach (var configuration in model.RootElement.GetProperty("configurations").EnumerateArray())
        {
            foreach (var target in configuration.GetProperty("targets").EnumerateArray())
            {
                using var targetJson = await ReadAsync(PathBoundary.Resolve(reply, target.GetProperty("jsonFile").GetString()!), token);
                var value = targetJson.RootElement;
                if (value.TryGetProperty("sources", out var sources))
                {
                    foreach (var source in sources.EnumerateArray())
                    {
                        boundary.Allowed(source.GetProperty("path").GetString()!, root);
                    }
                }
                if (value.TryGetProperty("compileGroups", out var groups))
                {
                    foreach (var group in groups.EnumerateArray())
                    {
                        if (group.TryGetProperty("includes", out var includes))
                        {
                            foreach (var include in includes.EnumerateArray())

                            {
                                boundary.Allowed(include.GetProperty("path").GetString()!, root);
                            }
                        }
                        if (group.TryGetProperty("compileCommandFragments", out var flags))

                        {
                            boundary.CheckOptions(flags, build, token);
                        }
                    }
                }
                if (value.TryGetProperty("link", out var link) && link.TryGetProperty("commandFragments", out var fragments))
                {
                    boundary.CheckOptions(fragments, build, token);
                    foreach (var fragment in fragments.EnumerateArray())
                    {
                        var arguments = CMakeCommandLine.Split(fragment.GetProperty("fragment").GetString()!);
                        for (var i = 0; i < arguments.Length; i++)
                        {
                            var argument = arguments[i];
                            if (argument is "-L" or "-T" && i + 1 < arguments.Length)
                            {
                                boundary.Allowed(arguments[++i], build);
                            }
                            else if (argument.StartsWith("-L", StringComparison.Ordinal) && argument.Length > 2)
                            {
                                boundary.Allowed(argument[2..], build);
                            }
                            else if (argument.StartsWith("-Wl,", StringComparison.Ordinal))
                            {
                                foreach (var part in argument[4..].Split(',').Where(Path.IsPathFullyQualified))
                                {
                                    boundary.Allowed(part, build);
                                }
                            }
                            else if (!argument.StartsWith('-') && Path.GetExtension(argument).ToLowerInvariant() is ".a" or ".lib" or ".o" or ".obj" or ".ld")
                            {
                                boundary.Allowed(argument, build);
                            }
                        }
                    }
                }
            }
        }
    }

    internal static async Task ValidateDependenciesAsync(string root, ResolvedToolset tools,
        Dictionary<string, string> environment, CancellationToken token)
    {
        var build = PathBoundary.Resolve(root, ".build");
        var boundary = new InputBoundary(root, tools.RootDirectory);
        var lines = new StringBuilder();
        StudioXException? invalid = null;
        var count = 0;
        var gate = new object();
        var dependencyTree = true;
        var currentGraph = build;
        // 同一个 Ninja 查询中，一个 SDK 头文件往往出现上千次。Windows 展开 8.3 路径会访问磁盘，
        // 在首次核验成功后复用完全相同的原始记录。切换图或查询时清空，绝不跨构建复用。
        var checkedRecords = new HashSet<string>(StringComparer.Ordinal);
        var output = new StreamOutput(chunk =>
        {
            lock (gate)
            {
                if (invalid is not null)
                {
                    return;
                }
                // 大型 IDF 工程的依赖输出可达数十 MB。只拼接跨块的一行，避免每行复制整块剩余输出。
                var remaining = chunk.AsSpan();
                while (remaining.IndexOf('\n') is var end && end >= 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (lines.Length + end > 32768)
                    {
                        invalid = new StudioXException("ESPRESSIF_INPUTS", "Ninja 的输入记录超过了合法路径行长度。");
                        return;
                    }
                    var line = lines.Length == 0 ? remaining[..end] : lines.Append(remaining[..end]).ToString().AsSpan();
                    lines.Clear();
                    remaining = remaining[(end + 1)..];
                    if (line.IsWhiteSpace() || dependencyTree && !line.StartsWith("    ", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    count++;
                    try
                    {
                        var path = line.Trim().Trim('"').ToString();
                        if (!checkedRecords.Contains(path))
                        {
                            boundary.Allowed(path, currentGraph);
                            if (checkedRecords.Count < 65536)
                            {
                                checkedRecords.Add(path);
                            }
                        }
                    }
                    catch (StudioXException exception)
                    {
                        invalid = exception;
                        lines.Clear();
                        return;
                    }
                }
                lines.Append(remaining);
                if (lines.Length > 32768)
                {
                    invalid = new StudioXException("ESPRESSIF_INPUTS", "Ninja 的输入记录超过了合法路径行长度。");
                    lines.Clear();
                }
            }
        });
        var graphs = new[] { build, PathBoundary.Resolve(build, "bootloader") }
            .Where(path => File.Exists(PathBoundary.Resolve(path, "build.ninja"))).ToArray();
        if (graphs.Length == 0 || !HostPlatform.PathComparer.Equals(graphs[0], build))

        {
            throw new StudioXException("ESPRESSIF_INPUTS", "缺少主工程的 Ninja 构建图，无法核对编译依赖。");
        }
        // 构建服务已持有组件租约。Ninja -t deps 会逐个查询目标文件的时间戳。仅投影依赖图，
        // 避免为几百个目标文件逐次设置权限。只检查输入路径，不使用 Ninja 报告的时间戳状态。
        var ninja = tools.Tool("ninja");
        using var workspace = OperatingSystem.IsWindows() ? new ToolWorkspace() : null;
        var inputs = new List<string>();
        var copies = new List<string>();
        if (workspace is not null)
        {
            foreach (var graph in graphs)

            {
                copies.Add(await StageGraphAsync(workspace, graph, inputs, token));
            }
        }
        using var sandbox = OperatingSystem.IsWindows()
            ? new WindowsComponentSandbox(ninja, tools.RootDirectory, inputs, token)
            : null;
        for (var i = 0; i < graphs.Length; i++)
        {
            currentGraph = graphs[i];
            // 投影不改变原始路径的归属，所有相对依赖仍按原构建目录解析。
            var query = sandbox is null ? EspressifNativePath.ForProject(currentGraph) : copies[i];
            foreach (var mode in new[] { "deps", "inputs" })
            {
                dependencyTree = mode == "deps";
                checkedRecords.Clear();
                count = 0;
                var arguments = new List<string> { "-C", query, "-t", mode };
                if (mode == "inputs")
                {
                    arguments.Add("all");
                }
                var request = new ProcessRequest(ninja, arguments, sandbox is null ? EspressifNativePath.ForProject(root) : "",
                    TimeSpan.FromMinutes(2), environment, RemoveEnvironment: ToolsetEnvironment.AmbientVariables,
                    Output: output, StreamCompleteOutput: true)
                {
                    WriteDirectories = []
                };
                var result = OperatingSystem.IsWindows()
                    ? await sandbox!.RunAsync(request, token)
                    : await new ProcessRunner().RunAsync(request, token);
                // 依赖树会超过日志缓存上限；流式观察器检查完整输出，inputs 另覆盖嵌入资源与预编库。
                if (invalid is not null)
                {
                    throw invalid;
                }
                if (!result.Success || count == 0 || lines.Length > 0)
                {
                    throw new StudioXException("ESPRESSIF_INPUTS", "无法完整核对原生编译依赖：" + result.StandardError);
                }
            }
        }
        if (invalid is not null)
        {
            throw invalid;
        }
    }

    private static async Task<string> StageGraphAsync(ToolWorkspace workspace, string graph,
        List<string> inputs, CancellationToken token)
    {
        var copy = Directory.CreateDirectory(Path.Combine(workspace.DirectoryPath, Path.GetFileName(graph))).FullName;
        inputs.Add(copy);
        foreach (var relative in new[] { "build.ninja", "CMakeFiles/rules.ninja", ".ninja_deps", ".ninja_log" })
        {
            var file = PathBoundary.Resolve(graph, relative);
            if (!File.Exists(file))
            {
                continue;
            }
            var target = PathBoundary.Resolve(copy, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            WindowsFileIdentity.RequireSingleLink(source.SafeFileHandle, file);
            await using var destination = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, true);
            await source.CopyToAsync(destination, token);
            inputs.Add(target);
        }
        return copy;
    }

    private sealed class InputBoundary(string root, string tools)
    {
        private readonly string[] owners = [EspressifPathIdentity.NormalizePath(root), EspressifPathIdentity.NormalizePath(tools)];
        private readonly HashSet<string> checkedPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> checkedResponses = new(HostPlatform.PathComparer);
        private readonly HashSet<string> checkedCommands = new(StringComparer.Ordinal);

        // 某些 GCC 选项和嵌套响应文件没有出现在 File API 的 includes 中。
        // 在运行正式编译之前核对这些输入；同一次配置内只解析一遍相同的参数组。
        internal void CheckOptions(JsonElement fragments, string build, CancellationToken token)
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }
            var command = string.Join(" ", fragments.EnumerateArray().Select(f => f.GetProperty("fragment").GetString()));
            if (checkedCommands.Add(command))
            {
                CheckOptions(CMakeCommandLine.Split(command), build, token, 0);
            }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private void CheckOptions(string[] args, string build, CancellationToken token, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 12)

            {
                throw new StudioXException("ESPRESSIF_INPUTS", "编译响应文件嵌套过深。");
            }
            for (var i = 0; i < args.Length; ++i)
            {
                var arg = args[i];
                if (arg.StartsWith('@') && arg.Length > 1)
                {
                    var file = Path.GetFullPath(arg[1..], build);
                    Allowed(file, build);
                    if (checkedResponses.Add(file) && File.Exists(file))
                    {
                        using var input = File.OpenRead(file);
                        WindowsFileIdentity.RequireSingleLink(input.SafeFileHandle, file);
                        if (input.Length > 4 * 1024 * 1024)

                        {
                            throw new StudioXException("ESPRESSIF_INPUTS", "编译响应文件过大：" + file);
                        }
                        using var reader = new StreamReader(input);
                        CheckOptions(CMakeCommandLine.Split(reader.ReadToEnd()), build, token, depth + 1);
                    }
                }
                else if (arg.StartsWith("-Wp,", StringComparison.Ordinal) || arg.StartsWith("-Wa,", StringComparison.Ordinal) ||
                         arg.StartsWith("-Wl,", StringComparison.Ordinal))

                {
                    CheckOptions(arg[4..].Split(','), build, token, depth + 1);
                }
                else if (arg is "-include" or "-imacros" or "-isystem" or "-isysroot" or "-iquote" or "-idirafter"
                    or "-I" or "-B" or "-L" or "-T" or "--sysroot" or "--script")
                {
                    if (i + 1 < args.Length)
                    {
                        Allowed(args[++i], build);
                    }
                }
                else if (arg.StartsWith("-fplugin=", StringComparison.Ordinal) ||
                         arg.StartsWith("-specs=", StringComparison.Ordinal) ||
                         arg.StartsWith("--specs=", StringComparison.Ordinal) ||
                         arg.StartsWith("--sysroot=", StringComparison.Ordinal) ||
                         arg.StartsWith("--script=", StringComparison.Ordinal))

                {
                    Allowed(arg[(arg.IndexOf('=') + 1)..], build);
                }
                else if (arg.StartsWith("-include", StringComparison.Ordinal) || arg.StartsWith("-imacros", StringComparison.Ordinal) ||
                         arg.StartsWith("-isystem", StringComparison.Ordinal))

                {
                    Allowed(arg[8..], build);
                }
                else if (arg.Length > 2 && arg[0] == '-' && arg[1] is 'I' or 'B' or 'L' or 'T')

                {
                    Allowed(arg[2..], build);
                }
            }
        }

        internal void Allowed(string path, string baseDirectory)
        {
            var full = Path.GetFullPath(path, baseDirectory);
            if (checkedPaths.Contains(full))
            {
                return;
            }
            // 在 File.Exists / 打开句柄之前排除 UNC、设备、备用流和不属于输入根的盘符。
            if (OperatingSystem.IsWindows() && (full.StartsWith(@"\\", StringComparison.Ordinal) ||
                full.AsSpan(2).Contains(':') || !owners.Any(owner => char.ToUpperInvariant(owner[0]) == char.ToUpperInvariant(full[0]))))

            {
                throw new StudioXException("ESPRESSIF_EXTERNAL_INPUT", "构建输入必须来自本机工程或已锁定 SDK：" + path);
            }
            var absolute = EspressifPathIdentity.NormalizePath(full);
            foreach (var owner in owners)
            {
                if (absolute.Equals(owner, StringComparison.OrdinalIgnoreCase))
                {
                    checkedPaths.Add(full);
                    return;
                }
                if (absolute.StartsWith(owner.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    _ = PathBoundary.Resolve(owner, Path.GetRelativePath(owner, absolute).Replace('\\', '/'));
                    checkedPaths.Add(full);
                    return;
                }
            }
            throw new StudioXException("ESPRESSIF_EXTERNAL_INPUT", "构建输入不属于本工程或已锁定 SDK，不能生成下载凭据：" + path +
                "。请把组件、头文件、资源或预编库复制到工程内，或使用已锁定的 SDK/工具组件。");
        }
    }
    private static async Task<JsonDocument> ReadAsync(string path, CancellationToken token) => JsonDocument.Parse(await File.ReadAllTextAsync(path, token));
    private sealed class StreamOutput(Action<string> action) : IProgress<string>
    {
        public void Report(string value) => action(value);
    }
}
