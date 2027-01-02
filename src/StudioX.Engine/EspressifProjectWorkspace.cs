namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

/// <summary>旧 Xtensa/binutils 不支持 Unicode 路径；每个工程复用一个 ASCII 执行目录，校验后发布实际产物。</summary>
internal static class EspressifProjectWorkspace
{
    private static ParallelOptions FileOptionsFor(CancellationToken token) => new()
    {
        CancellationToken = token,
        MaxDegreeOfParallelism = BuildParallelism.FileWorkers
    };

    internal static async Task<BuildReport> ExecuteAsync(string dataDirectory, string root, ProjectManifest project, ResolvedToolset tools,
        ProjectBuildSettings settings, bool configureOnly, IProgress<string>? progress, IProgress<string>? output, CancellationToken token,
        Func<string, ProjectManifest, ResolvedToolset, ProjectBuildSettings, bool, IProgress<string>?, IProgress<string>?, CancellationToken, Task<BuildReport>> execute,
        EspressifBuildReuse? previous = null)
    {
        var stage = EspressifWorkspacePath.Project(dataDirectory, root);
        var owner = Path.GetDirectoryName(stage)!;
        // 绝不把用户工程本身当作可清理的私有目录，也不能把镜像递归复制回自身。
        if (Contains(root, stage) || Contains(stage, root))

        {
            throw new StudioXException("ESPRESSIF_WORKSPACE", "工程目录与私有构建目录重叠，请将工程放在 IDE 缓存之外。");
        }
        Directory.CreateDirectory(owner);
        using var lease = ToolUsageLease.Acquire(owner, maintenance: true);
        // 新建、清理后重建及缓存被系统回收时，发布目录和执行目录都可能尚不存在。
        var build = PathBoundary.Resolve(root, ".build");
        var stageBuild = PathBoundary.Resolve(stage, ".build");
        Directory.CreateDirectory(build);
        Directory.CreateDirectory(stageBuild);
        var native = EspressifNativePath.For(stage);
        if (!configureOnly && previous is not null &&
            await previous.TryReuseAsync(root, stage, project, tools, settings, progress, output, token) is { } reused)

        {
            return reused;
        }
        var stamp = await DebugSourceStamp.ComputeAsync(root, token);
        await SynchronizeInputsAsync(root, stage, token);
        // 复制工程可能覆盖一个曾经构建过的目录。不能因目的路径已有私有缓存就沿用旧配置。
        // 只撤销本工程私有目录的复用标记，由原生后端重新配置，不跟随缓存中记录的旧路径。
        if (!await OwnsPublishedCacheAsync(root, build, stage, token))

        {
            File.Delete(PathBoundary.Resolve(stageBuild, "studiox-idf-runtime.json"));
        }
        await SyncConfigurationAsync(root, stage, token);
        if (stamp != await DebugSourceStamp.ComputeAsync(root, token))
        {
            throw new StudioXException("ESPRESSIF_BUILD_CHANGED", "准备私有构建目录期间原工程发生变化，请重新编译。");
        }
        if (!await MatchesAsync(root, stage, stamp, await DebugSourceStamp.ComputeAsync(stage, token), token))
        {
            throw new StudioXException("ESPRESSIF_WORKSPACE", "私有构建目录与原工程输入不一致，未启动编译。请检查 SDK 配置和构建缓存。");
        }
        var aliases = new[] { native, stage }.Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(prefix => new[] { (From: prefix.Replace('\\', '/'), To: root.Replace('\\', '/')), (From: prefix, To: root) })
            .ToArray();
        string Display(string text)
        {
            foreach (var (from, to) in aliases)
            {
                text = text.Replace(from, to, StringComparison.OrdinalIgnoreCase);
            }
            return text;
        }
        var initial = await HashInputsAsync(stage, ProjectSourceSnapshot.Files(stage, token: token), token);
        try
        {
            File.Delete(PathBoundary.Resolve(stage, BuildReceipt.RelativePath));
            progress?.Report("在兼容目录构建，工程名称与源码路径保持中文。");
            var report = await execute(stage, project, tools, settings, configureOnly, progress,
                output is null ? null : new MappedOutput(text => output.Report(Display(text))), token);
            if (stamp != await DebugSourceStamp.ComputeAsync(root, token))
            {
                throw new StudioXException("ESPRESSIF_BUILD_CHANGED", "编译期间原工程发生变化，未发布产物，请重新编译。");
            }
            if (report.Success)
            {
                await PublishGeneratedInputsAsync(root, stage, initial, token);
            }
            var log = Display(report.Log);
            var logPath = PathBoundary.Resolve(build, "studiox-build.log");
            await File.WriteAllTextAsync(logPath, log, token);
            if (!report.Success)
            {
                return report with
                {
                    Log = log,
                    LogPath = logPath,
                    Artifacts = []
                };
            }

            // 独立产物可并发发布。日志已完成路径映射，不能被原始日志覆盖。所有工作退出后才签发凭据。
            var spaced = root.Any(char.IsWhiteSpace);
            var outputs = ToolsetSnapshot.Capture(stageBuild, token);
            await Parallel.ForEachAsync(outputs.Files, FileOptionsFor(token), async (relative, stop) =>
            {
                if (HostPlatform.PathComparer.Equals(relative, "studiox-build-receipt.json") ||
                    HostPlatform.PathComparer.Equals(relative, "studiox-build.log"))
                {
                    return;
                }
                if (relative == "CMakeCache.txt")
                {
                    // 真正的 CMake 缓存始终保留在执行目录。发布副本供健康检查与语言分析使用。
                    var cache = await File.ReadAllTextAsync(PathBoundary.Resolve(stageBuild, relative), stop);
                    await WritePublishedAsync(PathBoundary.Resolve(build, relative), Encoding.UTF8.GetBytes(Display(cache)), stop);
                    return;
                }
                // 用户组件也可以生成 JSON 资源，不能改写它们的内容或把它们当作 IDE 配置解析。
                if (Path.GetExtension(relative) == ".json" && IsBuildMetadata(relative))
                {
                    await PublishJsonAsync(stageBuild, build, relative, Display, spaced, stop);
                    return;
                }
                await CopyChangedAsync(stageBuild, build, relative, stop);
            });
            token.ThrowIfCancellationRequested();
            if (!configureOnly)
            {
                var receipt = await JsonStore.ReadAsync<BuildReceipt>(PathBoundary.Resolve(stage, BuildReceipt.RelativePath), token);
                var compiledStamp = await DebugSourceStamp.ComputeAsync(stage, token);
                var publishedStamp = await DebugSourceStamp.ComputeAsync(root, token);
                if (receipt.SourceStamp != compiledStamp || !await MatchesAsync(root, stage, publishedStamp, compiledStamp, token) ||
                    project != await ProjectService.ReadAsync(root, token))
                {
                    throw new StudioXException("ESPRESSIF_BUILD_CHANGED", "发布前源码或构建配置已变化，旧固件未获得下载凭据。");
                }
                var published = receipt with
                {
                    SourceStamp = publishedStamp,
                    EspressifLayout = await EspressifFlashLayoutReader.ParseAsync(root, ".build/flasher_args.json", project.Espressif!.Target, token: token)
                };
                var candidate = await EspressifBuildReuse.CaptureAsync(root, stage, tools, settings, published,
                    report.Artifacts.Select(Display).ToArray(), token);
                if (published.Project != project || published.ToolFingerprint != tools.Fingerprint ||
                    !EspressifBuildReuse.ImagesMatch(root, published, token))

                {
                    throw new StudioXException("ESPRESSIF_BUILD_CHANGED", "发布的固件或调试符号与本次构建不一致，未生成下载凭据。");
                }
                await JsonStore.WriteAsync(PathBoundary.Resolve(root, BuildReceipt.RelativePath), published, token);
                token.ThrowIfCancellationRequested();
                candidate?.Remember(root);
            }
            return report with
            {
                Log = log,
                LogPath = logPath,
                Artifacts = report.Artifacts.Select(Display).ToArray()
            };
        }
        catch (Exception error)
        {
            try
            {
                var receipt = PathBoundary.Resolve(root, BuildReceipt.RelativePath);
                if (File.Exists(receipt))
                {
                    File.Delete(receipt);
                }
                Directory.CreateDirectory(PathBoundary.Resolve(root, ".build"));
                await File.AppendAllTextAsync(PathBoundary.Resolve(root, ".build/studiox-build.log"),
                    "\n兼容构建或产物发布失败：\n" + Display(error.ToString()), CancellationToken.None);
            }
            catch (Exception cleanup)
            {
                throw new AggregateException("兼容构建失败，撤销凭据或保存原始诊断时也发生错误。", error, cleanup);
            }
            throw;
        }
    }

    private static async Task<Dictionary<string, string>> HashInputsAsync(string stage, IEnumerable<string> paths,
        CancellationToken token)
    {
        // 每个工作线程只写自己的槽位，按原遍历顺序组装结果，避免改变多个文件同时出错时的检查顺序。
        var files = paths.ToArray();
        var hashes = new string[files.Length];
        await Parallel.ForAsync(0, files.Length, FileOptionsFor(token), (index, stop) =>
        {
            using var stream = File.OpenRead(PathBoundary.Resolve(stage, files[index]));
            hashes[index] = Convert.ToHexString(ToolsetCatalog.HashToolFile(stream, stop));
            return ValueTask.CompletedTask;
        });
        var result = new Dictionary<string, string>(files.Length, StringComparer.Ordinal);
        for (var i = 0; i < files.Length; i++)
        {
            result.Add(files[i], hashes[i]);
        }
        return result;
    }

    // 先核对整批变更，避免只写回一半配置才发现 SDK 删除了组件或改动了业务文件。
    internal static async Task PublishGeneratedInputsAsync(string root, string stage, IReadOnlyDictionary<string, string> initial,
        CancellationToken token)
    {
        var current = ProjectSourceSnapshot.Files(stage, token: token).ToHashSet(StringComparer.Ordinal);
        foreach (var previous in initial.Keys)
        {
            if (current.Contains(previous))
            {
                continue;
            }
            var advice = previous.StartsWith("managed_components/", StringComparison.Ordinal)
                ? "请核对组件依赖，把已停用的托管组件备份移出工程后再编译。"
                : "请检查自定义 CMake 脚本，避免删除工程输入。";
            throw new StudioXException("ESPRESSIF_BUILD_CHANGED", $"SDK 在私有目录移除了 {previous}，原文件已保留。{advice}");
        }
        var config = await EspressifModuleSdkConfig.ReadConfigurationPathAsync(stage, token);
        if (config is not null && config.StartsWith(".studiox/", StringComparison.OrdinalIgnoreCase))
        {
            var source = PathBoundary.Resolve(root, config);
            if (!File.Exists(source) || await HashAsync(source, token) != await HashAsync(PathBoundary.Resolve(stage, config), token))

            {
                throw new StudioXException("ESPRESSIF_BUILD_CHANGED",
                                    $"SDK 需要改写 {config}。为保护 IDE 元数据，未覆盖原文件。请将 SDKCONFIG 指向工程根目录的 sdkconfig。");
            }
        }
        var hashes = await HashInputsAsync(stage, current.Where(initial.ContainsKey), token);
        var changes = new List<string>();
        foreach (var relative in current)
        {
            token.ThrowIfCancellationRequested();
            if (initial.TryGetValue(relative, out var before) && before == hashes[relative])

            {
                continue;
            }
            if (relative is not ("sdkconfig" or "sdkconfig.old" or "dependencies.lock") &&
                !relative.StartsWith("managed_components/", StringComparison.Ordinal) &&
                !await IsCustomConfigurationAsync(root, stage, relative, config, initial, token))

            {
                throw new StudioXException("ESPRESSIF_BUILD_CHANGED", "SDK 修改了非生成输入，未覆盖原工程：" + relative);
            }
            changes.Add(relative);
        }
        foreach (var relative in changes)
        {
            var original = PathBoundary.Resolve(root, relative);
            if (initial.TryGetValue(relative, out var expected) != File.Exists(original) ||
                expected is not null && expected != await HashAsync(original, token))

            {
                throw new StudioXException("ESPRESSIF_BUILD_CHANGED", "发布 SDK 配置前原文件发生变化，未覆盖：" + relative);
            }
            await CopyChangedAsync(stage, root, relative, token);
        }
    }

    // 原生描述也可能由工程脚本写入。只允许本次选中的 SDK 配置，不能用 config_file 把普通工程输入变成可写文件。
    private static async Task<bool> IsCustomConfigurationAsync(string root, string stage, string relative, string? config,
        IReadOnlyDictionary<string, string> initial, CancellationToken token)
    {
        if (config is null || relative != config && relative != config + ".old" ||
            config.Split('/').Any(part => part.StartsWith('.')))
        {
            return false;
        }
        var name = Path.GetFileName(config);
        var parts = name.Split('.', '-', '_');
        if (!parts.Contains("sdkconfig", StringComparer.OrdinalIgnoreCase) ||
            parts.Any(part => part.ToLowerInvariant() is "defaults" or "rename" or "old"))
        {
            return false;
        }

        var original = PathBoundary.Resolve(root, relative);
        if (initial.ContainsKey(relative) && (!File.Exists(original) || !await IsSdkConfigAsync(original, token)))

        {
            return false;
        }
        var generated = PathBoundary.Resolve(stage, relative);
        // .old 只能是编译前配置的逐字节副本，不接受单独生成的任意文件。
        if (relative != config && (!initial.TryGetValue(config, out var previous) || previous != await HashAsync(generated, token)))

        {
            return false;
        }
        return await IsSdkConfigAsync(generated, token);
    }

    private static async Task<bool> IsSdkConfigAsync(string path, CancellationToken token)
    {
        if (new FileInfo(path).Length > 2 * 1024 * 1024)
        {
            return false;
        }
        var hasOption = false;
        foreach (var line in await File.ReadAllLinesAsync(path, token))
        {
            var text = line.Trim();
            if (text.Length == 0)
            {
                continue;
            }
            if (text.StartsWith("# CONFIG_", StringComparison.Ordinal) && text.EndsWith(" is not set", StringComparison.Ordinal))
            {
                text = text[2..^" is not set".Length];
            }
            else if (text.StartsWith('#'))
            {
                continue;
            }
            else
            {
                var separator = text.IndexOf('=');
                if (separator < 0)
                {
                    return false;
                }
                text = text[..separator];
            }
            if (!text.StartsWith("CONFIG_", StringComparison.Ordinal) || text.Length == "CONFIG_".Length ||
                text.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            {
                return false;
            }
            hasOption = true;
        }
        return hasOption;
    }

    private static bool Contains(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return !Path.IsPathFullyQualified(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool IsBuildMetadata(string relative) =>
        relative is "studiox-idf-runtime.json" or "studiox-module-base.json" or
            "compile_commands.json" or "project_description.json" or "flasher_args.json" or
            "bootloader/compile_commands.json" or "bootloader/project_description.json" ||
        relative.StartsWith(".cmake/api/v1/reply/", StringComparison.Ordinal);

    private static async Task<bool> MatchesAsync(string root, string stage, string original, string copy, CancellationToken token)
    {
        if (original == copy)
        {
            return true;
        }
        // 原生配置记录按所属工程绑定绝对目录。仅跨目录校验用已验证的相对路径和配置内容，
        // 构建开始、结束以及下载校验仍使用各自的完整指纹。
        return File.Exists(PathBoundary.Resolve(root, EspressifModuleSdkConfig.BaseRelativePath)) &&
            File.Exists(PathBoundary.Resolve(stage, EspressifModuleSdkConfig.BaseRelativePath)) &&
            await DebugSourceStamp.ComputeEspressifMirrorAsync(root, token) == await DebugSourceStamp.ComputeEspressifMirrorAsync(stage, token);
    }

    private static async Task<bool> OwnsPublishedCacheAsync(string root, string build, string stage, CancellationToken token)
    {
        var cache = PathBoundary.Resolve(build, "CMakeCache.txt");
        var marker = PathBoundary.Resolve(build, "studiox-idf-runtime.json");
        if (!File.Exists(cache) || !File.Exists(marker) || new FileInfo(cache).Length > 8 * 1024 * 1024 ||
            !await EspressifBuildBackend.HasCMakeHomeAsync(cache, root, stage, token))

        {
            return false;
        }
        try
        {
            var identity = await JsonStore.ReadBoundedAsync<JsonElement>(marker, 128 * 1024, "ESPRESSIF_CACHE", token);
            return identity.ValueKind == JsonValueKind.Object && identity.TryGetProperty("projectDirectory", out var path) &&
                path.ValueKind == JsonValueKind.String &&
                string.Equals(path.GetString()!.Replace('/', Path.DirectorySeparatorChar), root, HostPlatform.PathComparison);
        }
        catch (Exception error) when (error is JsonException or StudioXException { Code: "ESPRESSIF_CACHE" })
        {
            // 这份发布记录只决定是否复用私有缓存，不参与工程和工具锁的校验。
            return false;
        }
    }

    private static async Task SyncConfigurationAsync(string root, string stage, CancellationToken token)
    {
        // 工程清理 .build 后，不得由私有缓存重新引入已经移除的模块配置。
        const string generated = EspressifModuleSettings.GeneratedConfigPath;
        if (File.Exists(PathBoundary.Resolve(root, generated)))
        {
            await CopyChangedAsync(root, stage, generated, token);
        }
        else if (File.Exists(PathBoundary.Resolve(stage, generated)))
        {
            File.Delete(PathBoundary.Resolve(stage, generated));
        }
        if (await EspressifModuleSdkConfig.ReadBaseAsync(root, token) is { } nativeBase)
        {
            var relative = Path.GetRelativePath(root, nativeBase).Replace('\\', '/');
            await CopyChangedAsync(root, stage, relative, token);
            await EspressifModuleSdkConfig.WriteBaseAsync(stage, relative, token);
        }
        else if (File.Exists(PathBoundary.Resolve(stage, EspressifModuleSdkConfig.BaseRelativePath)))
        {
            File.Delete(PathBoundary.Resolve(stage, EspressifModuleSdkConfig.BaseRelativePath));
        }

        // 自定义 SDKCONFIG 可以位于 .studiox 或 .build。首次创建私有副本时也要沿用原生选择。
        var config = await EspressifModuleSdkConfig.ReadConfigurationPathAsync(root, token);
        var prior = await EspressifModuleSdkConfig.ReadConfigurationPathAsync(stage, token);
        const string description = EspressifModuleSdkConfig.DescriptionPath;
        var destination = PathBoundary.Resolve(stage, description);
        if (config is null || (config == generated && prior != generated &&
            (await EspressifModuleConfiguration.ReadSettingsAsync(root, token)).HasOverrides))
        {
            // 启用模块覆盖时，生成配置已由上面独立同步，首次编译无需引入旧的 IDF 描述。
            if (File.Exists(destination))
            {
                File.Delete(destination);
            }
            return;
        }
        if (config.StartsWith(".build/", StringComparison.OrdinalIgnoreCase) && config != generated)
        {
            await CopyChangedAsync(root, stage, config, token);
        }
        if (prior == config)
        {
            return;
        }
        // 仅传递已校验的工程内配置选择。reconfigure 将重建描述，不能把旧的构建路径带入私有目录。
        await JsonStore.WriteAsync(destination, new
        {
            project_path = stage.Replace('\\', '/'),
            config_file = PathBoundary.Resolve(stage, config).Replace('\\', '/')
        }, token);
    }

    // 上次可能在复制中断电，或被清理程序只移走了部分文件。以实际目录为准，不信任旧 inputs.json。
    // 连同空的 INCLUDE_DIRS 一起镜像，否则新建或移除组件时 CMake 看到的目录集与工程不同。
    internal static async Task SynchronizeInputsAsync(string root, string stage, CancellationToken token)
    {
        if (((File.GetAttributes(root) | File.GetAttributes(stage)) & FileAttributes.ReparsePoint) != 0)

        {
            throw new StudioXException("PATH_LINK", "构建输入不接受目录链接。");
        }
        // 先串行处理删除和文件/目录互换，再并发比较、原子替换，不能让清理与复制操作交叉。
        var pending = new List<string>();
        SyncDirectory("", true);
        await Parallel.ForEachAsync(pending, FileOptionsFor(token), async (path, stop) =>
            await CopyChangedAsync(root, stage, path, stop));

        void SyncDirectory(string relative, bool hasSource)
        {
            token.ThrowIfCancellationRequested();
            string Child(string name) => relative.Length == 0 ? name : relative + "/" + name;
            Dictionary<string, FileSystemInfo> Entries(string parent)
            {
                var entries = new Dictionary<string, FileSystemInfo>(StringComparer.Ordinal);
                var directory = relative.Length == 0 ? parent : PathBoundary.Resolve(parent, relative);
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (relative.Length == 0 && (entry.Name.Equals(".build", StringComparison.OrdinalIgnoreCase) ||
                        entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    PathBoundary.ValidateFileName(entry.Name);
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)

                    {
                        throw new StudioXException("PATH_LINK", "构建输入不接受链接：" + entry.FullName);
                    }
                    entries.Add(entry.Name, entry);
                }
                return entries;
            }

            var source = hasSource ? Entries(root) : new Dictionary<string, FileSystemInfo>();
            foreach (var (name, old) in Entries(stage))
            {
                if (source.TryGetValue(name, out var current) && (old is DirectoryInfo) == (current is DirectoryInfo))

                {
                    continue;
                }
                var path = Child(name);
                if (old is DirectoryInfo)
                {
                    SyncDirectory(path, false);
                    Directory.Delete(PathBoundary.Resolve(stage, path), recursive: false);
                }
                else
                {
                    File.Delete(PathBoundary.Resolve(stage, path));
                }
            }
            foreach (var (name, entry) in source)
            {
                var path = Child(name);
                if (entry is DirectoryInfo)
                {
                    Directory.CreateDirectory(PathBoundary.Resolve(stage, path));
                    SyncDirectory(path, true);
                }
                else
                {
                    pending.Add(path);
                }
            }
        }
    }

    private static async Task CopyChangedAsync(string source, string destination, string relative, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var input = PathBoundary.Resolve(source, relative);
        var target = PathBoundary.Resolve(destination, relative);
        using var read = File.OpenRead(input);
        var existing = new FileInfo(target);
        if (existing.Exists && existing.Length == read.Length)
        {
            using var previous = File.OpenRead(target);
            var remaining = read.Length;
            if (remaining == previous.Length)
            {
                // 这里仅判断内容是否相同，逐块精确比对，遇到首处差异即停止。凭据哈希仍单独计算。
                var block = (int)Math.Min(remaining, 64 * 1024);
                var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(2 * block);
                try
                {
                    while (remaining > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        var count = (int)Math.Min(remaining, block);
                        read.ReadExactly(buffer, 0, count);
                        previous.ReadExactly(buffer, block, count);
                        if (!buffer.AsSpan(0, count).SequenceEqual(buffer.AsSpan(block, count)))
                        {
                            break;
                        }
                        remaining -= count;
                    }
                    token.ThrowIfCancellationRequested();
                    if (remaining == 0)
                    {
                        return;
                    }
                    read.Position = 0;
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                }
            }
        }
        await ReplaceAsync(target, write => read.CopyToAsync(write, token), token);
    }

    // 取消、断电或磁盘空间不足时不能把半份 sdkconfig、构建描述或编译数据库留给下一次构建。
    private static async Task ReplaceAsync(string target, Func<Stream, Task> write, CancellationToken token)
    {
        var parent = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(parent);
        var temp = Path.Combine(parent, Path.GetRandomFileName());
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (stream)
            {
                await write(stream);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private static async Task WritePublishedAsync(string path, ReadOnlyMemory<byte> content, CancellationToken token)
    {
        if (File.Exists(path) && new FileInfo(path).Length == content.Length &&
            (await File.ReadAllBytesAsync(path, token)).AsSpan().SequenceEqual(content.Span))
        {
            return;
        }
        await ReplaceAsync(path, stream => stream.WriteAsync(content, token).AsTask(), token);
    }

    private static async Task PublishJsonAsync(string source, string target, string relative, Func<string, string> display,
        bool spaced, CancellationToken token)
    {
        var input = await File.ReadAllBytesAsync(PathBoundary.Resolve(source, relative), token);
        using var json = JsonDocument.Parse(input);
        using var buffer = new MemoryStream();
        var changed = false;
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Rewrite(json.RootElement, writer, text =>
            {
                var mapped = display(text);
                changed |= mapped != text;
                return mapped;
            }, spaced && Path.GetFileName(relative) == "compile_commands.json");
        }
        await WritePublishedAsync(PathBoundary.Resolve(target, relative),
            changed ? buffer.GetBuffer().AsMemory(0, (int)buffer.Length) : input, token);
    }

    private static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token));
    }

    private static void Rewrite(JsonElement value, Utf8JsonWriter writer, Func<string, string> display, bool splitCommands = false)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    // 先按原始 CMake 命令分词，再替换目录，避免中文工程名中的空格拆开 -I、源文件或响应文件。
                    if (splitCommands && property.NameEquals("command") && !value.TryGetProperty("arguments", out _))
                    {
                        writer.WriteStartArray("arguments");
                        foreach (var argument in CMakeCommandLine.Split(property.Value.GetString()!))

                        {
                            writer.WriteStringValue(display(argument));
                        }
                        writer.WriteEndArray();
                        continue;
                    }
                    writer.WritePropertyName(property.Name);
                    Rewrite(property.Value, writer, display);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    Rewrite(item, writer, display, splitCommands);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(display(value.GetString()!));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    private sealed class MappedOutput(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
