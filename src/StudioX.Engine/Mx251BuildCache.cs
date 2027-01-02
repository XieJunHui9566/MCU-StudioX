namespace StudioX.Engine;

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudioX.Foundation;

/// <summary>只复用本进程内成功完成的构建；配置仍先运行，生成输入和产物内容都参与比较。</summary>
internal static class Mx251BuildCache
{
    private sealed record Entry(string Inputs, string[] Files, byte[][] Digests);
    private static readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<string> InputsAsync(string root, ProjectManifest project, string sourceStamp,
        ResolvedToolset tools, ResolvedToolset buildTools, IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Text(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\0"));
        Text(sourceStamp);
        Text(JsonSerializer.Serialize(project, JsonStore.Options));
        Text(tools.RootDirectory);
        Text(tools.Fingerprint);
        Text(buildTools.RootDirectory);
        Text(buildTools.Fingerprint);
        // CMake 每次先配置，用户选项、生成的 SDK 源码以及构建命令变化均使缓存失效。
        var inputs = PathBoundary.Resolve(root, ".build/mx251-cmake/mx251-inputs.json");
        using var specification = JsonDocument.Parse(await File.ReadAllTextAsync(inputs, token));
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { inputs,
            PathBoundary.Resolve(root, ".build/mx251-cmake/build.ninja"),
            PathBoundary.Resolve(root, ".build/mx251-cmake/CMakeCache.txt") };
        foreach (var source in specification.RootElement.GetProperty("sources").EnumerateArray())
        {
            paths.Add(PathBoundary.Resolve(root, Path.GetRelativePath(root, source.GetProperty("file").GetString()!).Replace('\\', '/')));
        }
        foreach (var include in specification.RootElement.GetProperty("includeDirectories").EnumerateArray())
        {
            var directory = PathBoundary.Resolve(root, Path.GetRelativePath(root, include.GetString()!).Replace('\\', '/'));
            var snapshot = ToolsetSnapshot.Capture(directory, token);
            foreach (var file in snapshot.Files)
            {
                paths.Add(PathBoundary.Resolve(directory, file));
            }
        }
        var ordered = paths.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var digests = await HashFilesAsync(ordered, token);
        for (var i = 0; i < ordered.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Text(ordered[i]);
            hash.AppendData(digests[i]);
        }
        // 只绑定实际传给工具的稳定配置。运行租约与临时目录仅管理本次执行的生命周期。
        foreach (var (key, value) in environment.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (key == Mx251OutputLease.EnvironmentKey || key == Mx251VerifiedTools.EnvironmentKey)
            {
                continue;
            }
            Text(key);
            Text(value);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static async Task<bool> TryReuseAsync(string root, string inputs, CancellationToken token)
    {
        if (!entries.TryGetValue(root, out var entry) || entry.Inputs != inputs)
        {
            return false;
        }
        var directory = PathBoundary.Resolve(root, ".build/mx251/latest");
        if (!Directory.Exists(directory))
        {
            return false;
        }
        var current = ToolsetSnapshot.Capture(directory, token).Files.ToHashSet(StringComparer.Ordinal);
        if (!current.SetEquals(entry.Files))
        {
            return false;
        }
        var digests = await HashFilesAsync(entry.Files, token, directory);
        for (var i = 0; i < entry.Files.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!digests[i].AsSpan().SequenceEqual(entry.Digests[i]))
            {
                return false;
            }
        }
        return true;
    }

    internal static async Task RememberAsync(string root, string inputs, CancellationToken token)
    {
        var directory = PathBoundary.Resolve(root, ".build/mx251/latest");
        var files = ToolsetSnapshot.Capture(directory, token).Files.ToArray();
        var digests = await HashFilesAsync(files, token, directory);
        token.ThrowIfCancellationRequested();
        entries[root] = new(inputs, files, digests);
    }

    // 每次都读取完整内容。并发任务只写各自的槽位，汇总时仍按原顺序追加路径和二进制摘要。
    private static async Task<byte[][]> HashFilesAsync(string[] files, CancellationToken token, string? directory = null)
    {
        var digests = new byte[files.Length][];
        await BuildParallelism.HashFilesAsync(Enumerable.Range(0, files.Length), files.Length, token, (i, stop) =>
        {
            var path = directory is null ? files[i] : PathBoundary.Resolve(directory, files[i]);
            using var stream = File.OpenRead(path);
            digests[i] = ToolsetCatalog.HashToolFile(stream, stop);
        });
        return digests;
    }

    internal static void Forget(string root) => entries.TryRemove(root, out _);
}
