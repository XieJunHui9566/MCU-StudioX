namespace StudioX.Application.Updates;

using System.Text.Json;
using StudioX.Foundation;
using static StudioX.Updater.UpdateFiles;

/// <summary>只读写当前用户的更新目录。频率、已验证目录及防回退序号使用同一个原子文件。</summary>
internal sealed class UpdateCache
{
    internal sealed record Settings(bool AutoCheck = true, bool AutoDownload = false, DateTimeOffset? LastChecked = null,
        DateTimeOffset? LastAttempt = null, long Sequence = 0, byte[]? Catalog = null);
    internal string Location
    {
        get;
    }

    internal UpdateCache(string directory)
    {
        Location = Path.GetFullPath(directory);
        if (!Path.GetFileName(Location).Equals("updates", StringComparison.OrdinalIgnoreCase))

        {
            throw new IOException("更新缓存目录无效。");
        }
        var parent = Root(Path.GetDirectoryName(Location)!);
        if (Path.Exists(At(parent, ".studiox/project.json")) || Path.Exists(At(parent, "release.json")))

        {
            throw new IOException("不能把工程或安装目录用作更新缓存。");
        }
        Directory.CreateDirectory(At(parent, "updates"));
        _ = Root(Location);
    }

    private string FileAt(string name) => At(Root(Location), name);

    internal Settings Load()
    {
        var path = FileAt("online.json");
        if (!File.Exists(path))
        {
            return new();
        }
        return JsonSerializer.Deserialize<Settings>(Read(path, 2 * 1024 * 1024), JsonStore.Options) ??
            throw new InvalidDataException("无法读取更新偏好。");
    }

    internal string? LastResult()
    {
        var path = FileAt("last-result.txt");
        return File.Exists(path) ? System.Text.Encoding.UTF8.GetString(Read(path, 128 * 1024)).Trim() : null;
    }

    internal async Task<Settings> ChangeAsync(Func<Settings, Settings> modify, CancellationToken token)
    {
        // 多个工作台可以同时检查，晚到的老目录不能覆盖已接受的新目录。
        using var guard = new FileStream(FileAt("online.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = Load();
        var changed = modify(current);
        if (current != changed)

        {
            await JsonStore.WriteAsync(FileAt("online.json"), changed, token).ConfigureAwait(false);
        }
        return changed;
    }

    internal Task<Settings> AcceptAsync(FeedCatalog signed, byte[] catalog, CancellationToken token) =>
        ChangeAsync(current =>
        {
            if (current.Sequence > signed.Sequence || current.Sequence == signed.Sequence &&
                !catalog.AsSpan().SequenceEqual(current.Catalog))

            {
                throw new InvalidDataException("服务器返回了旧目录或重复序号的不同内容，已保留上次校验结果。");
            }
            return current with
            {
                Catalog = catalog,
                Sequence = signed.Sequence,
                LastChecked = DateTimeOffset.UtcNow
            };
        }, token);

    internal FeedCatalog Verified(OnlineUpdateFeed feed, Settings settings)
    {
        var signed = feed.Verify(settings.Catalog ?? throw new InvalidDataException("请先检查 IDE 更新。"));
        if (signed.Sequence != settings.Sequence)
        {
            throw new InvalidDataException("更新目录序号不匹配，请重新检查。");
        }
        return signed;
    }

    internal void Retire(string except)
    {
        // 只回收该缓存中按摘要命名且内容确实匹配的旧在线包。用户自行保存的本机补丁不在此范围内。
        foreach (var path in Directory.EnumerateFiles(Root(Location), "*.mcupdate"))
        {
            var digest = Path.GetFileNameWithoutExtension(path);
            if (digest == except || !FeedVerification.IsDigest(digest))
            {
                continue;
            }
            try
            {
                var file = OnlineUpdateFeed.PackagePath(Location, digest);
                if (new FileInfo(file).Length <= 130 * 1024 * 1024 && HashFile(file) == digest)
                {
                    File.Delete(file);
                }
            }
            catch (IOException error)
            {
                System.Diagnostics.Trace.WriteLine(error);
            }
            catch (UnauthorizedAccessException error)
            {
                System.Diagnostics.Trace.WriteLine(error);
            }
        }
    }
}
