namespace StudioX.Engine.Zephyr;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudioX.Foundation;

/// <summary>每个工程只保留一份 Zephyr 构建图。私有校验记录在沙箱可见的目录之外。</summary>
internal sealed class ZephyrBuildWorkspace
{
    internal const string PublishedMarker = ".build/zephyr/.studiox-cache";
    private readonly string root;
    private readonly string key;
    private readonly string state;
    private readonly string marker;
    private string identity = "";
    internal string Owner
    {
        get;
    }
    internal string DirectoryPath
    {
        get;
    }
    internal string Source => Path.Combine(DirectoryPath, "src");
    internal string Build => Path.Combine(DirectoryPath, "build");

    internal ZephyrBuildWorkspace(string data, string projectDirectory)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory));
        key = Digest(OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root);
        Owner = PathBoundary.Resolve(data, "zephyr/r/" + key[..16]);
        if (Within(root, Owner) || Within(Owner, root))

        {
            throw new StudioXException("ZEPHYR_CACHE_PATH", "工程目录不能与 Zephyr 私有构建目录重叠。");
        }
        DirectoryPath = PathBoundary.Resolve(Owner, "w");
        state = PathBoundary.Resolve(Owner, "verified.json");
        marker = PathBoundary.Resolve(root, PublishedMarker);
    }

    private static bool Within(string parent, string path) => HostPlatform.PathComparer.Equals(parent, path) ||
        path.StartsWith(parent + Path.DirectorySeparatorChar, HostPlatform.PathComparison);
    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private sealed record Record(string Identity, string Tree, string Generation, long CompletedUtcTicks);

    internal async Task<bool> PrepareAsync(ZephyrSourceSnapshot.Snapshot inputs, ProjectManifest project,
        ResolvedToolset tools, string ninja, CancellationToken token)
    {
        Directory.CreateDirectory(Owner);
        var ownerFile = PathBoundary.Resolve(Owner, "owner");
        if (!File.Exists(ownerFile) && !Directory.EnumerateFileSystemEntries(Owner).Any())

        {
            await JsonStore.WriteAsync(ownerFile, key, token);
        }
        if (!File.Exists(ownerFile) || !await MatchesAsync(ownerFile, key, token))

        {
            throw new StudioXException("ZEPHYR_CACHE_OWNER", "无法确认 Zephyr 私有目录归属，已保留目录：" + Owner);
        }

        // 除了 SDK 内容及目录，还绑定实际的 Ninja 引擎和生成兼容脚本的 IDE 模块。
        identity = Digest(JsonSerializer.Serialize(new
        {
            root,
            project,
            inputs.Configuration,
            tools.RootDirectory,
            tools.Fingerprint,
            ninja,
            Workspace = ZephyrNativePath.Resolve(Owner),
            Sdk = ZephyrNativePath.Resolve(tools.RootDirectory),
            Engine = typeof(ZephyrBuildWorkspace).Module.ModuleVersionId
        }, JsonStore.Options));
        var prior = await ReadAsync<Record>(state, token);
        // 先消费上次成功记录。取消、进程中止或部分写入后不得继续使用这棵树。
        File.Delete(state);
        var reusable = prior is not null && prior.Identity == identity && Directory.Exists(DirectoryPath) &&
            prior.CompletedUtcTicks > 0 && prior.CompletedUtcTicks < DateTime.UtcNow.Ticks &&
            await MatchesAsync(marker, prior.Generation, token) &&
            File.Exists(PathBoundary.Resolve(Build, "build.ninja")) &&
            File.Exists(PathBoundary.Resolve(Build, "CMakeCache.txt")) &&
            prior.Tree == await FingerprintAsync(token);
        if (!reusable && Directory.Exists(DirectoryPath))
        {
            // 清理目标只由工程路径推导，绝不跟随 CMake 缓存或工程标记中的路径。
            _ = ToolsetSnapshot.Capture(DirectoryPath, token);
            Directory.Delete(DirectoryPath, recursive: true);
        }
        Directory.CreateDirectory(Source);
        Directory.CreateDirectory(Build);
        if (!await SynchronizeAsync(inputs.Files, reusable ? prior!.CompletedUtcTicks : 0, token))
        {
            // 时间分辨率不足或系统时钟回拨时 Ninja 可能漏编。保留刚核对的源码，在本次构建内自动重配。
            _ = ToolsetSnapshot.Capture(Build, token);
            Directory.Delete(Build, recursive: true);
            Directory.CreateDirectory(Build);
            reusable = false;
        }
        if (inputs.Stamp != await ZephyrSourceSnapshot.HashAsync(Source, token) ||
            inputs.Stamp != await ZephyrSourceSnapshot.HashAsync(root, token))

        {
            throw new StudioXException("ZEPHYR_SOURCE_CHANGED", "准备构建快照期间工程发生变化，请重新编译。");
        }
        return reusable;
    }

    internal async Task CommitAsync(string tree, CancellationToken token)
    {
        var generation = Guid.NewGuid().ToString("N");
        await JsonStore.WriteAsync(marker, generation, token);
        await JsonStore.WriteAsync(state, new Record(identity, tree, generation, DateTime.UtcNow.Ticks), token);
    }

    private static async Task<T?> ReadAsync<T>(string file, CancellationToken token) where T : class
    {
        if (!File.Exists(file) || new FileInfo(file).Length > 4096)
        {
            return null;
        }
        try
        {
            return await JsonStore.ReadBoundedAsync<T>(file, 4096, "ZEPHYR_CACHE_SIZE", token);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (StudioXException e) when (e.Code == "JSON_EMPTY")
        {
            return null;
        }
    }

    private static async Task<bool> MatchesAsync(string file, string expected, CancellationToken token) =>
        !string.IsNullOrEmpty(expected) && await ReadAsync<string>(file, token) == expected;

    // 不能只看源文件长度和修改时间。只替换字节变化的文件，并让 Ninja 看到新的修改时间。
    private async Task<bool> SynchronizeAsync(string[] files, long previousBuild, CancellationToken token)
    {
        var resetRequired = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = BuildParallelism.FileWorkers, CancellationToken = token };
        await Parallel.ForEachAsync(files, options, async (relative, stop) =>
        {
            var destination = PathBoundary.Resolve(Source, relative);
            using var input = File.OpenRead(PathBoundary.Resolve(root, relative));
            if (previousBuild != 0 && File.Exists(destination))
            {
                using var previous = File.OpenRead(destination);
                if (input.Length == previous.Length &&
                    ToolsetCatalog.HashToolFile(input, stop).AsSpan().SequenceEqual(ToolsetCatalog.HashToolFile(previous, stop)))

                {
                    return;
                }
                input.Position = 0;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temporary = destination + "." + Guid.NewGuid().ToString("N");
            await using (var copy = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))

            {
                await input.CopyToAsync(copy, stop);
            }
            if (previousBuild != 0 && File.GetLastWriteTimeUtc(temporary).Ticks <= previousBuild)

            {
                Interlocked.Exchange(ref resetRequired, 1);
            }
            File.Move(temporary, destination, true);
        });
        return resetRequired == 0;
    }

    // Ninja 的依赖判断同时使用内容和时间。校验私有源码、生成器、依赖数据库、对象文件和最终镜像。
    internal async Task<string> FingerprintAsync(CancellationToken token)
    {
        var snapshot = ToolsetSnapshot.Capture(DirectoryPath, token);
        var files = snapshot.Files.Order(StringComparer.Ordinal).ToArray();
        var digests = new byte[files.Length][];
        var times = new long[files.Length];
        await BuildParallelism.HashFilesAsync(Enumerable.Range(0, files.Length), files.Length, token, (i, stop) =>
        {
            var file = PathBoundary.Resolve(DirectoryPath, files[i]);
            using var input = File.OpenRead(file);
            if (OperatingSystem.IsWindows())
            {
                WindowsFileIdentity.RequireSingleLink(input.SafeFileHandle, file);
            }
            times[i] = File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks;
            digests[i] = ToolsetCatalog.HashToolFile(input, stop);
        });
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var i = 0; i < files.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(Encoding.UTF8.GetBytes(files[i] + "\0"));
            hash.AppendData(BitConverter.GetBytes(times[i]));
            hash.AppendData(digests[i]);
        }
        if (!snapshot.MatchesDirectory(DirectoryPath, token))

        {
            throw new StudioXException("ZEPHYR_CACHE_CHANGED", "校验期间 Zephyr 工作区发生变化，请重新编译。");
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
