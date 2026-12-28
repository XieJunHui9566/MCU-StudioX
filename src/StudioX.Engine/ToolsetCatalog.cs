namespace StudioX.Engine;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using StudioX.Foundation;
using StudioX.Packages;

public sealed class ToolsetCatalog
{
    private readonly ToolComponentActivation? activation;
    public ToolsetCatalog(string rootDirectory, string? userDataDirectory = null)
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        if (userDataDirectory is not null)
        {
            activation = new(userDataDirectory);
            ToolUsageLease.RegisterUseGuard(RootDirectory, root =>
                activation.IsEnabled(Path.GetFileName(Path.GetDirectoryName(root))!, Path.GetFileName(root)));
        }
    }
    private readonly SemaphoreSlim verificationGate = new(1, 1);
    private readonly Dictionary<string, VerifiedTree> verified = new(HostPlatform.PathComparer);
    private sealed record VerifiedTree(string Fingerprint, ToolsetManifest Manifest, ToolsetSnapshot Snapshot,
        IReadOnlyDictionary<string, VerifiedToolFile> Files);

    // 清单公开了可变字典，调用方改动自己的解析结果不能污染下一次校验。
    private static ToolsetManifest CopyManifest(ToolsetManifest manifest) => manifest with
    {
        Executables = new(manifest.Executables, StringComparer.Ordinal),
        Sha256 = new(manifest.Sha256, StringComparer.Ordinal),
        ComponentVersions = manifest.ComponentVersions is null ? null : new(manifest.ComponentVersions, StringComparer.Ordinal),
        ResourceDirectories = manifest.ResourceDirectories is null ? null : new(manifest.ResourceDirectories, StringComparer.Ordinal)
    };
    public string RootDirectory
    {
        get;
    }
    public bool IsEnabled(string id, string version) => activation?.IsEnabled(id, version) ?? true;
    public void RequireEnabled(string id, string version)
    {
        if (!IsEnabled(id, version))
        {
            throw new StudioXException("TOOLSET_DISABLED", $"开发环境组件 {id} / {version} 已禁用，请在组件管理中启用。工程不会改用其他版本。");
        }
    }
    public async Task SetEnabledAsync(string id, string version, bool enabled, CancellationToken token = default)
    {
        PackValidator.Token(id);
        PackValidator.Version(version);
        if (activation is null)
        {
            throw new StudioXException("TOOLS_ACTIVATION", "组件启用管理需要独立用户数据目录。");
        }
        using var lease = ToolUsageLease.Acquire(PathBoundary.Resolve(RootDirectory, id + "/" + version), maintenance: true);
        await activation.SetEnabledAsync(id, version, enabled, token);
    }
    // 目录枚举、JSON 解析和路径检查包含同步工作；即使异步 I/O 命中缓存也不能占用调用方的 UI 线程。
    public Task<ResolvedToolset> ResolveAsync(string id, string version, string compilerId, CancellationToken cancellationToken = default,
        bool forceVerification = false, IProgress<string>? progress = null, bool allowDisabled = false)
        => Task.Run(() => ResolveInBackgroundAsync(id, version, compilerId, cancellationToken, forceVerification, progress, allowDisabled), cancellationToken);
    /// <summary>恢复组件时完整核验内容；调用方必须持有此精确目录的独占租约。</summary>
    public Task<ResolvedToolset> VerifyForMaintenanceAsync(string id, string version, string compilerId, ToolUsageLease lease,
        CancellationToken token = default, IProgress<string>? progress = null) => Task.Run(async () =>
    {
        PackValidator.Token(id);
        PackValidator.Version(version);
        var root = PathBoundary.Resolve(RootDirectory, id + "/" + version);
        lease.RequireMaintenance(root);
        await verificationGate.WaitAsync(token);
        try
        {
            return await ResolveCoreAsync(root, id, version, compilerId, true, progress, token);
        }
        catch
        {
            verified.Remove(root);
            throw;
        }
        finally
        {
            verificationGate.Release();
        }
    }, token);
    private async Task<ResolvedToolset> ResolveInBackgroundAsync(string id, string version, string compilerId, CancellationToken cancellationToken,
        bool forceVerification, IProgress<string>? progress, bool allowDisabled)
    {
        PackValidator.Token(id);
        PackValidator.Version(version);
        var root = PathBoundary.Resolve(RootDirectory, $"{id}/{version}");
        using var toolLease = ToolUsageLease.Acquire(root, ignoreActivation: allowDisabled);
        if (!allowDisabled)
        {
            RequireEnabled(id, version);
        }
        await verificationGate.WaitAsync(cancellationToken);
        try
        {
            return await ResolveCoreAsync(root, id, version, compilerId, forceVerification, progress, cancellationToken);
        }
        catch
        {
            verified.Remove(root);
            throw;
        }
        finally
        {
            verificationGate.Release();
        }
    }
    private async Task<ResolvedToolset> ResolveCoreAsync(string root, string id, string version, string compilerId,
        bool forceVerification, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(root, "toolset.json");
        if (!File.Exists(manifestPath))
        {
            throw new StudioXException("TOOLSET_MISSING", $"缺少开发环境组件：{id} {version}。请通过“准备工程开发环境组件”下载，或导入对应版本的 .mcutoolchain 文件。");
        }
        // 每次复核清单原始字节及完整目录快照。命中时无需重新解析大型哈希表、计算文件集差集。
        if (!forceVerification && verified.TryGetValue(root, out var previous) &&
            previous.Manifest.Id == id && previous.Manifest.Version == version && previous.Manifest.CompilerId == compilerId)
        {
            await using var source = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
            var current = Convert.ToHexStringLower(await SHA256.HashDataAsync(source, cancellationToken));
            if (current == previous.Fingerprint &&
                previous.Snapshot.Matches(ToolsetSnapshot.Capture(root, cancellationToken, previous.Snapshot.Count)))
            {
                var copy = CopyManifest(previous.Manifest);
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report($"开发环境组件 {id} / {version} 未变化，复用本次启动的校验结果（{copy.Sha256.Count:N0} 个文件）。");
                return new ResolvedToolset(copy, root, current) { VerifiedFiles = previous.Files };
            }
        }
        var manifestBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
        var jsonOffset = manifestBytes is [0xef, 0xbb, 0xbf, ..] ? 3 : 0;
        var manifest = JsonSerializer.Deserialize<ToolsetManifest>(manifestBytes.AsSpan(jsonOffset), JsonStore.Options)
            ?? throw new StudioXException("TOOLSET_MANIFEST", "工具清单没有有效内容。");
        if (manifest.FormatVersion != 1 || manifest.Id != id || manifest.Version != version ||
            !HostPlatform.IsSupported(manifest.Host) || manifest.Host != HostPlatform.Current || manifest.CompilerId != compilerId)
        {
            throw new StudioXException("TOOLSET_INCOMPATIBLE", "开发环境组件版本、宿主或编译器与器件要求不一致。");
        }
        if (manifest.Executables is null || manifest.Sha256 is null)
        {
            throw new StudioXException("TOOLSET_MANIFEST", "工具清单不完整。");
        }
        if (manifest.Purpose is not (null or "windows-native" or "esp-idf" or "esp8266-rtos-sdk" or "ag32-mapping" or "hdl-native" or "hdl-simulation" or "arduino" or "pic-xc8" or "pic-ipe" or "pic-mdb" or "zephyr" or "mx251" or "cmake-build"))
        {
            throw new StudioXException("TOOLSET_PURPOSE", "工具清单包含不支持的用途。");
        }
        if (manifest.ResourceDirectories is not null)
        {
            foreach (var relative in manifest.ResourceDirectories.Values)
            {
                if (!Directory.Exists(PathBoundary.Resolve(root, relative)))
                {
                    throw new StudioXException("TOOL_RESOURCE", "工具资源目录缺失：" + relative);
                }
            }
        }
        var requiredRoles = manifest.Purpose == "ag32-mapping"
            ? new[] { "python", "converter", "supra" }
            : manifest.Purpose == "mx251" ? Mx251Profile.RequiredRoles
            : manifest.Purpose == "cmake-build" ? new[] { "cmake", "ninja" }
            : manifest.Purpose == "pic-xc8" ? new[] { "xc8-cc" }
            : manifest.Purpose == "pic-ipe" ? new[] { "java", "ipecmd" }
            : manifest.Purpose == "pic-mdb" ? new[] { "java", "mdb", "ipecmd" }
            : manifest.Purpose == "zephyr" ? new[] { "cmake", "ninja", "python", "gcc", "gxx", "objcopy", "size" }
            : manifest.Purpose == "arduino" ? new[] { "arduino-cli", "gcc", "gxx", "objcopy", "size" }
            : manifest.Purpose == "hdl-native" ? new[] { "mapper" }
            : manifest.Purpose == "hdl-simulation" ? new[] { "iverilog", "vvp" }
            : manifest.Purpose is "esp-idf" or "esp8266-rtos-sdk"
            ? EspressifToolsetRequirements.RequiredRoles(manifest.Purpose)
            : manifest.Purpose == "windows-native"
            ? new[] { "gcc", "gxx", "ar", "ranlib", "as", "ld", "objcopy", "objdump", "size" }
            : id == "stc.sdcc"
            ? new[] { "cmake", "ninja", "sdcc", "sdar", "sdas8051", "sdld", "packihx" }
            : new[] { "cmake", "ninja", "gcc", "gxx", "objcopy", "size" };
        if (manifest.Purpose is "esp-idf" or "esp8266-rtos-sdk")
        {
            EspressifToolsetRequirements.ValidateResources(manifest, root);
        }
        foreach (var role in requiredRoles)
        {
            if (!manifest.Executables.TryGetValue(role, out var relative))
            {
                throw new StudioXException("TOOL_ROLE", $"开发环境组件缺少 {role}。");
            }
            var executable = PathBoundary.Resolve(root, relative);
            if (!File.Exists(executable))
            {
                throw new StudioXException("TOOL_MISSING", $"内置工具文件缺失：{relative}");
            }
        }
        var snapshot = ToolsetSnapshot.Capture(root, cancellationToken);
        foreach (var relative in manifest.Executables.Values)
        {
            if (!manifest.Sha256.ContainsKey(relative))
            {
                throw new StudioXException("TOOL_HASH", $"工具入口未纳入校验：{relative}");
            }
        }
        // GDB 内嵌 Python 可能在发行后的 share/gdb/python 下生成字节码。只容许有已索引 .py
        // 源文件对应的标准 CPython 缓存；任意其他新增文件仍视为开发环境组件被改动。
        var unexpected = snapshot.Files.Where(path => path != "toolset.json" && !manifest.Sha256.ContainsKey(path) &&
            !IsGdbPythonCache(path, manifest.Sha256))
            .ToArray();
        var missing = manifest.Sha256.Keys.Where(path => path == "toolset.json" || !snapshot.ContainsFile(path)).ToArray();
        if (unexpected.Length != 0 || missing.Length != 0)
        {
            var details = new List<string>();
            if (unexpected.Length != 0)
            {
                details.Add($"新增文件（{unexpected.Length}）：" + string.Join("、", unexpected.Order(StringComparer.Ordinal).Take(10)));
            }
            if (missing.Length != 0)
            {
                details.Add($"缺失文件（{missing.Length}）：" + string.Join("、", missing.Order(StringComparer.Ordinal).Take(10)));
            }
            throw new StudioXException("TOOL_HASH", $"工具目录与发行索引不一致：{id} / {version}。\n" + string.Join('\n', details));
        }
        var indexedCount = manifest.Sha256.Count;
        // 只复用本进程内成功校验的结果；重启、文件/目录元数据变化或手动检查均重新完整哈希。
        // 取消/失败不能留下可复用结果，仍覆盖 DLL、库、头文件和 OpenOCD 脚本，而不只是入口 exe。
        verified.Remove(root);
        progress?.Report($"完整校验开发环境组件 {id} / {version}（{indexedCount:N0} 个文件）…");
        if (manifest.Purpose == "mx251")
        {
            Mx251Profile.ValidateTools(new(manifest, root, fingerprint));
        }
        var completed = 0;
        var lastProgress = Stopwatch.GetTimestamp();
        // 组件级验证仍由 verificationGate 串行化。每批最多四个文件，避免大 SDK 同时打开过多句柄。
        var options = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) };
        var progressGate = new Lock();
        await Parallel.ForEachAsync(manifest.Sha256, options, async (entry, stop) =>
        {
            var (relative, expected) = entry;
            using var source = File.OpenRead(PathBoundary.Resolve(root, relative));
            // 小头文件已在后台线程，避免每次 Read 都调度异步工作。大文件保留内容校验中的取消点。
            var hash = source.Length <= 64 * 1024 ? SHA256.HashData(source) : await SHA256.HashDataAsync(source, stop);
            if (!Convert.ToHexString(hash).Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new StudioXException("TOOL_HASH", $"内置工具文件已损坏：{relative}");
            }
            if (progress is null)
            {
                return;
            }
            lock (progressGate)
            {
                completed++;
                if (Stopwatch.GetElapsedTime(lastProgress).TotalMilliseconds >= 250)
                {
                    progress.Report($"校验开发环境组件 {id} / {version}… {completed * 100 / indexedCount}%（{completed:N0}/{indexedCount:N0}）");
                    lastProgress = Stopwatch.GetTimestamp();
                }
            }
        });
        var after = ToolsetSnapshot.Capture(root, cancellationToken, snapshot.Count);
        var afterManifest = await File.ReadAllBytesAsync(manifestPath, cancellationToken);
        if (!snapshot.Matches(after) || !manifestBytes.AsSpan().SequenceEqual(afterManifest))
        {
            var changed = snapshot.FirstDifference(after) ?? "toolset.json";
            throw new StudioXException("TOOL_CHANGED", "校验期间工具目录发生变化（" + changed + "），请等待更新完成后重试。");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var verifiedFiles = after.VerifiedFiles(manifest.Sha256);
        verified[root] = new(fingerprint, CopyManifest(manifest), after, verifiedFiles);
        progress?.Report($"校验开发环境组件 {id} / {version}… 100%（{completed:N0}/{indexedCount:N0}）");
        return new ResolvedToolset(manifest, root, fingerprint) { VerifiedFiles = verifiedFiles };
    }
    public IEnumerable<string> ManifestPaths()
    {
        if (!Directory.Exists(RootDirectory))
        {
            yield break;
        }
        // 只枚举约定的 ID/版本层级；备份、修复临时目录和 SDK 内的同名文件不是已安装开发环境组件。
        foreach (var id in Directory.EnumerateDirectories(RootDirectory).Where(p => !Path.GetFileName(p).StartsWith('.') && (File.GetAttributes(p) & FileAttributes.ReparsePoint) == 0))
        {
            foreach (var version in Directory.EnumerateDirectories(id).Where(p => !Path.GetFileName(p).StartsWith('.') && (File.GetAttributes(p) & FileAttributes.ReparsePoint) == 0))
            {
                var manifest = Path.Combine(version, "toolset.json");
                if (File.Exists(manifest))
                {
                    yield return manifest;
                }
            }
        }
    }

    private static bool IsGdbPythonCache(string path, IReadOnlyDictionary<string, string> indexed)
    {
        const string basePath = "gcc/share/gdb/python/";
        const string cacheSegment = "/__pycache__/";
        if (!path.StartsWith(basePath, StringComparison.Ordinal))
        {
            return false;
        }
        var cacheStart = path.LastIndexOf(cacheSegment, StringComparison.Ordinal);
        if (cacheStart < basePath.Length - 1)
        {
            return false;
        }
        var fileName = path[(cacheStart + cacheSegment.Length)..];
        if (fileName.Contains('/'))
        {
            return false;
        }
        var match = Regex.Match(fileName, @"^([A-Za-z_][A-Za-z0-9_]*)\.cpython-[0-9]+(?:\.opt-[0-9]+)?\.pyc$", RegexOptions.CultureInvariant);
        return match.Success && indexed.ContainsKey(path[..cacheStart] + "/" + match.Groups[1].Value + ".py");
    }
}
