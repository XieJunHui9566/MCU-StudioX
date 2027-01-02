namespace StudioX.Application;

using System.Security.Cryptography;
using StudioX.Application.Editing;
using StudioX.Engine;
using StudioX.Foundation;

public sealed partial class GraphicalSnapshotService
{
    public Task<GraphicalSnapshotPreview> PreviewAsync(string root, string path, CancellationToken token = default,
        string? region = null, string? draft = null, string? draftBase = null,
        GraphicalSnapshotReport? review = null) => Task.Run(async () =>
    {
        var snapshot = await ReadAsync(root, token) ?? throw Stale();
        var (head, _) = await ReadGitAsync(root, token);
        if (review != null && (review.Id != snapshot.Id || review.CurrentGit != head))
        {
            throw Stale();
        }
        var file = PathBoundary.Resolve(root, path);
        if (!Include(Path.GetFileName(path)) || path.Split('/').SkipLast(1).Any(SkipDirectory))

        {
            throw new StudioXException(Error, "文件不在再生成保护范围内。");
        }
        snapshot.Image.Files.TryGetValue(path, out var before);
        var disk = File.Exists(file) ? await BoundedFile.ReadAllBytesAsync(file, FileLimit, Error, token) : null;
        if (before == null && disk == null)
        {
            throw Stale();
        }
        var original = before == null ? null : Decode(before, token);
        var current = disk == null ? null : Decode(disk, token);
        var baseline = Describe(original, before);
        var text = Describe(current, disk);
        var proposed = before == null ? text : baseline;
        var conflict = false;
        var bytes = before;
        if (region != null || draft != null)
        {
            if (original == null || current == null || region != null && draft != null)

            {
                throw new StudioXException(Error, "按区恢复和三方合并要求两侧均为可读取文本，请分别选择操作。");
            }
            if (region != null)

            {
                proposed = RestoreRegion(baseline, text, region, token);
            }
            else
            {
                EditorTextSafety.Validate(draft!, token);
                // 再生成后才开始的编辑，以标签实际保存基线为准。不能把用户有意撤销的生成结果再次加回。
                if (draftBase != null)
                {
                    EditorTextSafety.Validate(draftBase, token);
                    baseline = draftBase;
                }
                var merged = GraphicalSnapshotEdits.Merge(baseline, text, draft!, token);
                conflict = merged == null;
                proposed = merged ?? draft!;
            }
            EditorTextSafety.Validate(proposed, token);
            bytes = ProjectFileService.Encode(current.Encoding, proposed);
            if (bytes.Length > FileLimit)
            {
                throw new StudioXException(Error, "恢复内容超过 4 MiB。");
            }
        }
        var diff = before == null ? "新增文件，快照中不存在，不会自动删除。\n" + GraphicalSnapshotEdits.Diff("", text, token)
            : conflict ? "同一位置在磁盘和编辑稿中均有改动，不会自动合并。\n" +
                "编辑基线 → 磁盘\n" + GraphicalSnapshotEdits.Diff(baseline, text, token) + "编辑基线 → 编辑稿\n" +
                GraphicalSnapshotEdits.Diff(baseline, proposed, token)
            : "当前磁盘 → 拟恢复\n" + GraphicalSnapshotEdits.Diff(text, proposed, token);
        if (before != null && disk != null && original != null && current != null && region == null && draft == null &&
            !original.Encoding.Preamble.SequenceEqual(current.Encoding.Preamble))

        {
            diff = "整文件恢复会同时还原原始文本编码及 BOM。\n" + diff;
        }
        if (disk != null && (File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
        {
            diff = "文件只读，不能恢复。\n" + diff;
            bytes = null;
        }
        if (bytes != null && disk != null && bytes.AsSpan().SequenceEqual(disk))
        {
            bytes = null;
        }
        return new GraphicalSnapshotPreview(snapshot.Id, path, region, baseline, text, proposed, diff, conflict, disk, bytes)
        {
            GitAtPreview = head
        };
    }, token);

    private static string Describe(Decoded? value, byte[]? bytes) => value?.Text ?? (bytes == null ? "" :
        $"无法安全显示文本，只能整文件按原始字节恢复。{bytes.Length} 字节，SHA-256 {Convert.ToHexString(SHA256.HashData(bytes))}");

    // 调用方已取得工程维护租约并确认没有待保存的编辑。预览和确认之间的生成、换目录与旧快照均不得覆盖。
    public Task RestoreAsync(string root, GraphicalSnapshotPreview preview, CancellationToken token = default) => Task.Run(async () =>
    {
        if (!preview.CanRestore || preview.Bytes == null)

        {
            throw new StudioXException(Error, "预览不能直接恢复，请检查冲突、只读状态或新增文件。");
        }
        using var lease = Acquire(root);
        var snapshot = await ReadAsync(root, token);
        if (snapshot?.Id != preview.SnapshotId || !snapshot.Image.Files.ContainsKey(preview.Path))
        {
            throw Stale();
        }
        // 即使两条分支的文件逐字相同，也不能把旧分支上确认的操作带到新分支。
        var (head, _) = await ReadGitAsync(root, token);
        if (head != preview.GitAtPreview)
        {
            throw Stale();
        }
        var file = PathBoundary.Resolve(root, preview.Path);
        var expected = preview.Expected;
        if (expected != null)
        {
            Check(file, expected);
            if (Decode(expected, token) is { } old)

            {
                await new LocalHistoryService(dataDirectory).CaptureAsync(root, preview.Path, old.Text, "再生成恢复前", token);
            }
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        }
        var temporary = PathBoundary.Resolve(root, preview.Path + ".tmp-" + Guid.NewGuid().ToString("N"));
        var backup = PathBoundary.Resolve(root, preview.Path + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))

            {
                output.Write(preview.Bytes);
            }
            token.ThrowIfCancellationRequested();
            file = PathBoundary.Resolve(root, preview.Path);
            if (expected == null)
            {
                GraphicalSources.InvalidateBuild(root);
                File.Move(temporary, file, overwrite: false);
                return;
            }
            Check(file, expected);
            GraphicalSources.InvalidateBuild(root);
            File.Replace(temporary, file, backup);
            // 外部工具可能在最后一次核对与替换之间抢先写入，必须检查实际换出的文件。
            try
            {
                Check(backup, expected);
            }
            catch (Exception mismatch)
            {
                try
                {
                    Check(file, preview.Bytes);
                    File.Replace(backup, file, null);
                }
                catch (Exception collision)
                {
                    throw new AggregateException($"恢复遇到并发修改，请核对保留的原件 {backup}。", mismatch, collision);
                }
                throw Stale();
            }
            File.Delete(backup);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }, token);

    private static void Check(string file, byte[] expected)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.IsReadOnly || info.Length != expected.Length ||
            (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw Stale();
        }
        using var stream = File.OpenRead(file);
        if (!SHA256.HashData(stream).AsSpan().SequenceEqual(SHA256.HashData(expected)))
        {
            throw Stale();
        }
    }
}
