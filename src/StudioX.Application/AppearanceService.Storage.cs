namespace StudioX.Application;

using System.Security.Cryptography;
using StudioX.Foundation;

public sealed partial class AppearanceService
{
    public sealed record BackgroundCopy(string Name, long Bytes, DateTime LastWriteUtc);

    // 多个 IDE 实例共享用户目录。保存和确认清理不得交错，无法取得租约时保留文件。
    private FileStream AcquireWriteGuard()
    {
        Directory.CreateDirectory(dataRoot);
        return new FileStream(PathBoundary.Resolve(dataRoot, "appearance.lock"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    public Task<IReadOnlyList<BackgroundCopy>> ReviewUnusedAsync(BackgroundSettings committed, BackgroundSettings draft,
        CancellationToken token = default) => Task.Run(() => ReviewCopiesAsync(committed, draft, token), token);

    private async Task<IReadOnlyList<BackgroundCopy>> ReviewCopiesAsync(BackgroundSettings committed, BackgroundSettings draft,
        CancellationToken token)
    {
        var root = AssetRoot;
        if (!Directory.Exists(root))
        {
            return [];
        }
        var saved = await LoadAsync(token);
        var reserved = new[] { saved.Asset, committed.Asset, draft.Asset };
        var result = new List<BackgroundCopy>();
        foreach (var file in new DirectoryInfo(root).EnumerateFiles())
        {
            token.ThrowIfCancellationRequested();
            // 只识别本服务导入的平面目录和内容寻址文件，忽略临时文件、链接与手动放入的文件。
            var name = file.Name;
            var limit = Images.Contains(file.Extension) ? ImageLimit : Videos.Contains(file.Extension) ? VideoLimit : 0;
            if (name.Length <= 65 || name[64] != '.' || name.AsSpan(0, 64).ContainsAnyExcept("0123456789abcdef") ||
                name.Length != 64 + file.Extension.Length || file.Length <= 0 || file.Length > limit ||
                (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0 ||
                reserved.Contains(name, StringComparer.OrdinalIgnoreCase))

            {
                continue;
            }
            result.Add(new(name, file.Length, file.LastWriteTimeUtc));
        }
        return result.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
    }

    public async Task<long> RemoveUnusedAsync(IReadOnlyList<BackgroundCopy> reviewed, BackgroundSettings committed,
        BackgroundSettings draft, CancellationToken token = default)
    {
        var plan = reviewed.ToArray();
        return await Task.Run(async () =>
        {
            using var guard = AcquireWriteGuard();
            var files = await ReviewCopiesAsync(committed, draft, token);
            if (!files.SequenceEqual(plan))
            {
                throw Changed();
            }
            // 先核实全部内容再开始删除。即使文件与缓存同名，也不能误删被用户替换的素材。
            foreach (var file in files)
            {
                await using var stream = File.OpenRead(PathBoundary.Resolve(AssetRoot, file.Name));
                var hash = await SHA256.HashDataAsync(stream, token);
                if (!Convert.ToHexString(hash).Equals(file.Name[..64], StringComparison.OrdinalIgnoreCase))

                {
                    throw Changed();
                }
            }
            token.ThrowIfCancellationRequested();
            long removed = 0;
            try
            {
                foreach (var file in files)
                {
                    var entry = new FileInfo(PathBoundary.Resolve(AssetRoot, file.Name));
                    if (!entry.Exists || file.Bytes != entry.Length || file.LastWriteUtc != entry.LastWriteTimeUtc)

                    {
                        throw Changed();
                    }
                    entry.Delete();
                    removed += file.Bytes;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or StudioXException)
            {
                throw new StudioXException("BACKGROUND_CLEANUP", $"清理中断，已删除 {removed} 字节。{error.Message}", error);
            }
            return removed;
        }, token).ConfigureAwait(false);

        static StudioXException Changed() => new("BACKGROUND_CHANGED", "背景副本已变化或内容不符，请重新检查。");
    }
}
