namespace StudioX.Updater;

using System.Text.Json;
using StudioX.Foundation;
using static UpdateFiles;

/// <summary>先在同卷落盘全部新旧内容，再发布恢复标记。标记存在时只能回滚，不猜测上次是否启动成功。</summary>
internal sealed class UpdateTransaction(Action<string, string> probe, IUpdateSignatureVerifier? verifier = null)
{
    private readonly IUpdateSignatureVerifier trust = verifier ?? new LocalUpdateKey();
    private const string Cache = "package.mcupdate";
    private sealed record Journal(Guid Id, string PackageDigest);
    private static string Workspace(string root, Guid id) => At(root, $".studiox-update/tx-{id:N}");

    private static UpdateFile[] Operations(UpdatePlan plan) =>
        [.. plan.Files, new(UpdateFiles.Index, plan.BaseHash, plan.TargetHash)];

    internal async Task ApplyAsync(string root, IUpdateSource source, CancellationToken token = default)
    {
        // 获取补丁时不占用安装锁。发布恢复标记后，必须完成验证或回滚才能结束。
        var package = await source.GetPackagePathAsync(token);
        token.ThrowIfCancellationRequested();
        Apply(root, package);
    }

    internal void Apply(string root, string package)
    {
        root = Root(root);
        using var gate = InstallationActivity.EnterUpdate(root);
        RecoverPending(root);
        // 验签、基线、可替换文件和模块一致性检查均在动安装目录之前完成。
        using var input = File.OpenRead(package);
        var payload = UpdatePackage.Read(package, trust);
        var nextIndex = new ReleaseBaseline(root).Validate(payload);
        var plan = payload.Plan;
        var items = Operations(plan);
        var id = Guid.NewGuid();
        var stage = Workspace(root, id);
        if (Path.Exists(stage))
        {
            throw new IOException("更新暂存目录已存在。");
        }
        var pending = At(root, Pending);
        var published = false;
        Directory.CreateDirectory(stage);
        try
        {
            var cached = At(stage, Cache);
            WriteNew(cached, Read(package, 130 * 1024 * 1024));
            for (var i = 0; i < items.Length; i++)
            {
                var file = items[i];
                var original = At(root, file.Path);
                var backup = At(stage, $"{i}.old");
                var next = At(stage, $"{i}.new");
                WriteNew(backup, Read(original, file.Path == UpdateFiles.Index ? MaxIndex : MaxFile));
                RequireHash(backup, file.Before);
                File.SetLastWriteTimeUtc(backup, File.GetLastWriteTimeUtc(original));
                WriteNew(next, file.Path == UpdateFiles.Index ? nextIndex : payload.Blobs[file.After]);
                RequireHash(next, file.After);
            }
            var journal = At(stage, "journal.tmp");
            WriteNew(journal, JsonSerializer.SerializeToUtf8Bytes(new Journal(id, HashFile(cached))));
            File.Move(journal, pending);
            published = true;
            try
            {
                for (var i = 0; i < items.Length; i++)
                {
                    var file = items[i];
                    var path = At(root, file.Path);
                    var next = At(stage, $"{i}.new");
                    RequireHash(next, file.After);
                    RequireHash(path, file.Before);
                    File.Replace(next, path, null);
                    RequireHash(path, file.After);
                }
                Console.WriteLine($"正在验证本机修订 {plan.Revision} 的桌面启动和深浅主题。");
                probe(root, stage);
                foreach (var file in items)
                {
                    RequireHash(At(root, file.Path), file.After);
                }
                Complete(root, stage);
                published = false;
            }
            catch (Exception error)
            {
                try
                {
                    RollBack(root, stage, items);
                    published = false;
                }
                catch (Exception recovery)
                {
                    throw new AggregateException("更新和回滚均未完成，请保留暂存目录，解除占用后运行 recover。", error, recovery);
                }
                throw new IOException("更新失败，已自动回滚并核对原文件。", error);
            }
        }
        finally
        {
            if (!published)
            {
                Clean(root, stage);
            }
        }
        Console.WriteLine($"更新成功，已通过启动检查。修订 {plan.Revision}，替换 {items.Length} 个文件（含发行清单）。");
    }

    internal void Recover(string root)
    {
        root = Root(root);
        using var gate = InstallationActivity.EnterUpdate(root);
        if (!RecoverPending(root))
        {
            Console.WriteLine("没有待恢复的更新。");
        }
    }

    private bool RecoverPending(string root)
    {
        var pending = At(root, Pending);
        if (!Path.Exists(pending))
        {
            return false;
        }
        var journal = JsonSerializer.Deserialize<Journal>(Read(pending, 1024)) ?? throw new InvalidDataException("更新恢复标记无效。");
        var stage = Root(Workspace(root, journal.Id));
        var cached = At(stage, Cache);
        UpdatePlan plan;
        using (File.OpenRead(cached))
        {
            RequireHash(cached, journal.PackageDigest);
            plan = UpdatePackage.Read(cached, trust).Plan;
        }
        var items = Operations(plan);
        var current = HashFile(At(root, UpdateFiles.Index));
        if (current != plan.BaseHash && current != plan.TargetHash)

        {
            throw new IOException("安装清单已被其他程序改变，已停止恢复并保留现场。");
        }
        // 恢复时目标可能只换了一半。只使用签名计划与原始清单核对路径，不能信任日志提供的目标路径。
        var backup = At(stage, $"{items.Length - 1}.old");
        var original = new ReleaseIndex(Read(File.Exists(backup) ? backup : At(root, UpdateFiles.Index), MaxIndex));
        if (original.Fingerprint != plan.BaseHash || Hash(original.Patch(plan.Files)) != plan.TargetHash)

        {
            throw new InvalidDataException("无法确认原始清单，已保留恢复现场。");
        }
        RollBack(root, stage, items);
        Clean(root, stage);
        Console.WriteLine("上次更新未完成，已恢复原版并核对原文件。");
        return true;
    }

    private static void RollBack(string root, string stage, UpdateFile[] items)
    {
        // 每一项都可重复恢复。即使有单个文件被外部进程锁住，也尽量还原其余模块并保留标记。
        var errors = new List<Exception>();
        for (int i = items.Length - 1; i >= 0; i--)
        {
            try
            {
                var file = items[i];
                var path = At(root, file.Path);
                var current = HashFile(path);
                if (current == file.Before)
                {
                    continue;
                }
                if (current != file.After)
                {
                    throw new IOException($"发现外部修改，未覆盖。{file.Path}");
                }
                var backup = At(stage, $"{i}.old");
                RequireHash(backup, file.Before);
                File.Replace(backup, path, null);
                RequireHash(path, file.Before);
            }
            catch (Exception error)
            {
                errors.Add(error);
            }
        }
        if (errors.Count != 0)
        {
            throw new AggregateException("部分文件仍需恢复。", errors);
        }
        Complete(root, stage);
    }

    private static void Complete(string root, string stage) =>
        File.Move(At(root, Pending), At(stage, "completed.json"));

    private static void Clean(string root, string stage)
    {
        try
        {
            // 只清理本次生成或已验签恢复的独立事务目录，绝不递归清理整个更新根目录。
            Directory.Delete(Root(stage), recursive: true);
            var parent = At(root, ".studiox-update");
            if (!Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"更新暂存清理未完成。{stage} {ex.Message}");
        }
    }
}
