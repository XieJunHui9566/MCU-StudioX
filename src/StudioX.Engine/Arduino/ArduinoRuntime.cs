namespace StudioX.Engine.Arduino;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using StudioX.Foundation;

/// <summary>从经校验的固定工具组件建立私有 CLI 环境；不会读取系统 Arduino 配置或 PATH。</summary>
public sealed class ArduinoRuntime(ToolsetCatalog catalog, string dataDirectory)
{
    private readonly ConcurrentDictionary<string, ToolsetSnapshot> verifiedCopies = new(StringComparer.OrdinalIgnoreCase);
    public string LibraryRoot(ArduinoProjectSettings settings)
    {
        var identity = string.Join('\n', settings.Libraries.OrderBy(item => item.Name, StringComparer.Ordinal)
            .Select(item => item.Name + "@" + item.Version));
        return PathBoundary.Resolve(dataDirectory, "arduino/l/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..20]);
    }

    internal Task<Execution> OpenAsync(ArduinoProjectSettings settings, CancellationToken token, IProgress<string>? output = null) =>
        Task.Run(() => OpenCoreAsync(settings, token, output), token);

    private async Task<Execution> OpenCoreAsync(ArduinoProjectSettings settings, CancellationToken token, IProgress<string>? output)
    {
        settings.Validate();
        var platform = settings.Platform;
        var tools = await catalog.ResolveAsync(platform.ToolsetId, platform.CoreVersion, platform.CompilerId, token, progress: output);
        if (tools.Manifest.Purpose != "arduino" || tools.Manifest.ComponentVersions?.GetValueOrDefault("arduino-cli") != ArduinoProjectSettings.CliVersion ||
            tools.Manifest.ComponentVersions.GetValueOrDefault(platform.CoreId) != platform.CoreVersion)
        {
            throw new StudioXException("ARDUINO_RUNTIME", "Arduino 工具组件缺少锁定的 CLI / 核心版本：" + platform.DisplayName);
        }
        var use = ToolUsageLease.Acquire(tools.RootDirectory);
        ToolUsageLease? cacheLease = null;
        try
        {
            // AVR GCC 7 使用传统 Windows 路径 API；摘要缩短目录，完整内容仍逐项核验。
            var cache = PathBoundary.Resolve(dataDirectory, "arduino/r/" + tools.Fingerprint[..20]);
            Directory.CreateDirectory(cache);
            // CLI 会写索引与缓存；固定工具包只读，所有写入发生在独立用户数据目录。
            cacheLease = ToolUsageLease.Acquire(cache, maintenance: true);
            var seed = tools.ResourceDirectory("arduino-seed");
            var data = PathBoundary.Resolve(cache, "data");
            using var staging = Directory.Exists(data) ? null : new ArduinoSeedStage(cache);
            var candidate = staging?.DirectoryPath ?? data;
            if (staging != null)
            {
                output?.Report("首次准备 " + platform.DisplayName + " 私有核心和工具副本…");
                staging.PrepareCompression();
                // 只有新建且独占的核心副本可并行写入。库事务和构建产物仍按原顺序发布。
                var copyProgress = new SeedProgress("准备 Arduino 私有副本", output);
                var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = BuildParallelism.FileWorkers };
                await Parallel.ForEachAsync(ProjectSourceSnapshot.Files(seed, token: token), options, async (relative, stop) =>
                    {
                        var path = PathBoundary.Resolve(candidate, relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        using var input = File.OpenRead(PathBoundary.Resolve(seed, relative));
                        using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        if (input.Length <= 64 * 1024)
                        {
                            input.CopyTo(destination);
                        }
                        else
                        {
                            await input.CopyToAsync(destination, 256 * 1024, stop);
                        }
                        copyProgress.Advance();
                    });
            }
            var packages = PathBoundary.Resolve(candidate, "packages");
            if (staging == null && verifiedCopies.TryGetValue(packages, out var known) && known.MatchesDirectory(packages, token))
            {
                output?.Report("Arduino 私有工具副本未变化，复用本次启动的完整校验结果。");
                return new Execution(tools, cache, data, LibraryRoot(settings), use, cacheLease, dataDirectory);
            }
            verifiedCopies.TryRemove(packages, out _);
            output?.Report("完整校验 Arduino 私有工具副本…");
            var before = ToolsetSnapshot.Capture(packages, token);
            var indexed = tools.Manifest.Sha256.Where(item => item.Key.StartsWith("seed/packages/", StringComparison.Ordinal));
            var verifyProgress = new SeedProgress("校验 Arduino 私有工具副本", output);
            await BuildParallelism.HashFilesAsync(indexed, before.Count, token, (entry, stop) =>
            {
                var (relative, expected) = entry;
                using var file = File.OpenRead(PathBoundary.Resolve(candidate, relative[5..]));
                if (!Convert.ToHexString(ToolsetCatalog.HashToolFile(file, stop)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new StudioXException("ARDUINO_CACHE_CHANGED", "Arduino 私有工具内容变化，请删除此版本缓存后从固定组件重新恢复：" + relative);
                }
                verifyProgress.Advance();
            });
            var expectedFiles = indexed.Select(item => item.Key[14..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!before.MatchesDirectory(packages, token) || !expectedFiles.SetEquals(before.Files))
            {
                throw new StudioXException("ARDUINO_CACHE_CHANGED", "Arduino 私有工具目录包含未锁定文件，拒绝编译或上传。");
            }
            token.ThrowIfCancellationRequested();
            // 目录移动前完成全部校验。失败或取消时不发布半份核心，也不留下成套的 seed 临时树。
            staging?.Publish();
            verifiedCopies[PathBoundary.Resolve(data, "packages")] = before;
            return new Execution(tools, cache, data, LibraryRoot(settings), use, cacheLease, dataDirectory);
        }
        catch
        {
            cacheLease?.Dispose();
            use.Dispose();
            throw;
        }
    }

    // 进度接收方可能是非线程安全的日志写入器。
    private sealed class SeedProgress(string stage, IProgress<string>? output)
    {
        private readonly Lock progressGate = new();
        private int completed;
        private long last = Stopwatch.GetTimestamp();

        public void Advance()
        {
            if (output is null)
            {
                return;
            }
            Interlocked.Increment(ref completed);
            if (Stopwatch.GetElapsedTime(Volatile.Read(ref last)).TotalMilliseconds < 500)
            {
                return;
            }
            lock (progressGate)
            {
                if (Stopwatch.GetElapsedTime(last).TotalMilliseconds < 500)
                {
                    return;
                }
                output.Report($"{stage}… {Volatile.Read(ref completed):N0} 个文件");
                Volatile.Write(ref last, Stopwatch.GetTimestamp());
            }
        }
    }

    internal static async Task CopyAsync(string source, string target, CancellationToken token, IProgress<string>? output = null)
    {
        Directory.CreateDirectory(target);
        var copied = 0;
        var last = Stopwatch.GetTimestamp();
        foreach (var relative in ArduinoSourceSnapshot.Files(source))
        {
            token.ThrowIfCancellationRequested();
            var destinationPath = PathBoundary.Resolve(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            await using var input = File.OpenRead(PathBoundary.Resolve(source, relative));
            await using var destination = File.Create(destinationPath);
            await input.CopyToAsync(destination, token);
            copied++;
            if (output is not null && Stopwatch.GetElapsedTime(last).TotalMilliseconds >= 500)
            {
                output.Report("准备 Arduino 私有副本… " + copied.ToString("N0") + " 个文件");
                last = Stopwatch.GetTimestamp();
            }
        }
    }

    internal sealed class Execution(ResolvedToolset tools, string root, string data, string libraryRoot,
        ToolUsageLease use, ToolUsageLease cacheLease, string userData) : IDisposable
    {
        public ResolvedToolset Tools => tools;
        internal bool HasInventory
        {
            get
            {
                var path = PathBoundary.Resolve(data, "inventory.yaml");
                if (!File.Exists(path))
                {
                    return false;
                }
                if (OperatingSystem.IsWindows())
                {
                    WindowsFileIdentity.RequireSingleLink(path);
                }
                return true;
            }
        }
        public string LibraryRoot { get; set; } = libraryRoot;
        public async Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments, string workingDirectory,
            IProgress<string>? output, CancellationToken token, params string[] buildOutputs)
        {
            Directory.CreateDirectory(LibraryRoot);
            var downloads = Path.Combine(root, "downloads");
            var buildCache = Path.Combine(root, "build-cache");
            Directory.CreateDirectory(downloads);
            Directory.CreateDirectory(buildCache);
            var esp = Tools.Manifest.ComponentVersions?.ContainsKey("esp32:esp32") == true;
            var config = PathBoundary.Resolve(root, "cli-config.json");
            // 原子替换，不跟随同名的旧配置硬链接写入其他文件。
            Task WriteConfigAsync(string cliData) => JsonStore.WriteAsync(config, new
            {
                directories = new
                {
                    data = esp ? EspressifNativePath.For(cliData) : cliData,
                    downloads = esp ? EspressifNativePath.For(downloads) : downloads,
                    user = esp ? EspressifNativePath.For(LibraryRoot) : LibraryRoot
                },
                build_cache = new
                {
                    path = esp ? EspressifNativePath.For(buildCache) : buildCache
                },
                updater = new
                {
                    enable_notification = false
                },
                library = new
                {
                    enable_unsafe_install = false
                }
            }, token);
            foreach (var directory in buildOutputs)
            {
                Directory.CreateDirectory(directory);
            }
            // CLI 仅允许写入私有缓存、库事务和明确指定的产物目录。串口上传需要设备权限。
            var request = new ProcessRequest(Tools.Tool("arduino-cli"),
                ["--config-file", config, "--no-color", .. arguments], workingDirectory, TimeSpan.FromMinutes(10),
                ToolsetEnvironment.Create(Tools), Output: output);
            var inventory = PathBoundary.Resolve(data, "inventory.yaml");
            if (OperatingSystem.IsWindows() && arguments is ["lib", "list" or "search", ..])
            {
                // 首次用原版 CLI 在独立空目录生成安装标识。无需给整个私有核心和索引开放写权限。
                if (!File.Exists(inventory))
                {
                    using var stage = new ArduinoSeedStage(root);
                    var temp = stage.DirectoryPath;
                    await WriteConfigAsync(temp);
                    using (var setup = new WindowsBuildSandbox(request.Executable, config, temp, temp, [Tools.RootDirectory], [], token))
                    {
                        var initialized = await setup.RunAsync(request with
                        {
                            Arguments = ["--config-file", config, "--no-color", "version", "--json"],
                            WorkingDirectory = temp,
                            WriteDirectories = [temp],
                            Output = null
                        }, token);
                        if (!initialized.Success)
                        {
                            return initialized;
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    File.Move(PathBoundary.Resolve(temp, "inventory.yaml"), inventory);
                }
                await WriteConfigAsync(data);
                using var sandbox = new WindowsComponentSandbox(request.Executable, Tools.RootDirectory,
                    QueryInputs(config, inventory, token), token);
                return await sandbox.RunAsync(request with
                {
                    WorkingDirectory = "",
                    WriteDirectories = []
                }, token);
            }
            await WriteConfigAsync(data);
            if (OperatingSystem.IsWindows() && esp && arguments is ["compile", ..])

            {
                return await ArduinoEsp32Recipes.CompileAsync(request, arguments, Tools, config, data, userData,
                                    LibraryRoot, buildCache, buildOutputs, token);
            }
            if (OperatingSystem.IsWindows() && arguments is ["compile", ..])
            {
                output?.Report("Arduino AVR：仅在私有草图副本中构建，检查直接引用路径。原厂 32 位工具只支持低完整性作业，请只编译可信工程和库。\n");
                request = request with
                {
                    RemoveEnvironment = ToolsetEnvironment.AmbientVariables
                };
            }
            request = arguments switch
            {
                ["upload", ..] => request with { RequiresDeviceAccess = true },
                ["lib", "update-index", ..] => request with { IsPackageDownload = true, WriteDirectories = [data, downloads] },
                ["lib", "install", ..] => request with { IsPackageDownload = true, WriteDirectories = [downloads, LibraryRoot] },
                ["compile", ..] => request with { WriteDirectories = [buildCache, .. buildOutputs] },
                _ => request with { WriteDirectories = [] }
            };
            // 非 Windows 沿用 CLI 首次查询在私有目录中生成安装标识的流程。
            if (!OperatingSystem.IsWindows() && arguments is ["lib", "list", ..] && !File.Exists(inventory))
            {
                request = request with
                {
                    WriteDirectories = [data]
                };
            }
            return await new ProcessRunner().RunAsync(request, token);
        }

        private List<string> QueryInputs(string config, string inventory, CancellationToken token)
        {
            // 目录权限不继承。CLI 按名称枚举顶层头文件并读取库描述，不需要打开源码、工程或下载缓存。
            var inputs = new List<string> { config, data, inventory, LibraryRoot };
            foreach (var index in new[] { "library_index.json", "library_index.json.sig", "package_index.json",
                         "package_index.json.sig", "package_esp32_index.json" })
            {
                var path = PathBoundary.Resolve(data, index);
                if (File.Exists(path))
                {
                    inputs.Add(path);
                }
            }
            var libraries = PathBoundary.Resolve(LibraryRoot, "libraries");
            if (!Directory.Exists(libraries))
            {
                return inputs;
            }
            inputs.Add(libraries);
            foreach (var directory in Directory.EnumerateDirectories(libraries))
            {
                token.ThrowIfCancellationRequested();
                var library = PathBoundary.Resolve(libraries, Path.GetFileName(directory));
                inputs.Add(library);
                var properties = PathBoundary.Resolve(library, "library.properties");
                if (File.Exists(properties))
                {
                    inputs.Add(properties);
                }
                var headers = PathBoundary.Resolve(library, "src");
                if (Directory.Exists(headers))
                {
                    inputs.Add(headers);
                }
            }
            return inputs;
        }

        public void Dispose()
        {
            cacheLease.Dispose();
            use.Dispose();
        }
    }
}
