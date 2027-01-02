namespace StudioX.Application.Editing;

using System.Security.Cryptography;
using System.Text;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>仅接受工具实际提交的字节差异。模型只能给出本会话的句柄，不能指定恢复路径或内容。</summary>
internal sealed class AgentDiskCheckpoints(WorkbenchService services, string project)
{
    private const long Budget = 32L * 1024 * 1024;
    private readonly List<Entry> entries = [];
    private readonly SemaphoreSlim gate = new(1, 1);
    internal event Action? Changed;

    internal sealed record Entry(string Id, string Tool, string Manifest, ProjectFileDelta[] Files)
    {
        internal DateTimeOffset Created { get; } = DateTimeOffset.UtcNow;
        internal long Size { get; } = Files.Sum(f => (long)(f.Before?.Length ?? 0) + (f.After?.Length ?? 0));
        internal bool Restored
        {
            get; set;
        }
        private AgentEditPlan? review;
        internal AgentEditPlan Review()
        {
            review ??= new AgentEditPlan(Id, Id, Tool + $" · {Files.Length} 个文件", Files.Select(Preview).ToArray(), true)
            {
                CreatedUtc = Created
            };
            review.Status = Restored ? "restored" : "checkpoint";
            return review;
        }

        private static WorkspaceFileChange Preview(ProjectFileDelta delta)
        {
            static string Text(byte[]? data)
            {
                if (data is null)
                {
                    return "";
                }
                try
                {
                    using var reader = new StreamReader(new MemoryStream(data), new UTF8Encoding(false, true), true);
                    return reader.ReadToEnd();
                }
                catch (DecoderFallbackException)
                {
                    return $"[非 UTF 文本，按原始字节恢复 · SHA-256 {Convert.ToHexString(SHA256.HashData(data))}]";
                }
            }
            var old = Text(delta.Before);
            var next = Text(delta.After);
            return new(new(delta.Path, old, Encoding.UTF8, "", true), old, next, [new(0, old.Length, next)], false);
        }
    }

    internal Entry[] Entries
    {
        get
        {
            lock (entries)
            {
                return entries.ToArray();
            }
        }
    }

    internal Action<IReadOnlyList<ProjectFileDelta>> Capture(string tool)
    {
        var manifest = ManifestHash();
        return changes =>
        {
            if (changes.Count == 0)
            {
                return;
            }
            var entry = new Entry(Guid.NewGuid().ToString("N"), tool, manifest, changes.ToArray());
            ValidateSizeAndPaths(entry.Files);
            lock (entries)
            {
                entries.Add(entry);
                while (entries.Count > 32 || entries.Sum(e => e.Size) > Budget)
                {
                    entries.RemoveAt(0);
                }
            }
            Changed?.Invoke();
        };
    }

    private string ManifestHash()
    {
        if ((File.GetAttributes(project) & FileAttributes.ReparsePoint) != 0)

        {
            throw new StudioXException("CHECKPOINT_PROJECT", "工程目录已变为链接。");
        }
        using var file = File.OpenRead(PathBoundary.Resolve(project, ".studiox/project.json"));
        // 同一工程的副本可以有完全相同的清单和源码，不能在目录被换掉后继续回放旧事务。
        return AgentAccessService.ProjectBinding(project) + ":" + Convert.ToHexString(SHA256.HashData(file));
    }

    internal Entry Find(string id)
    {
        lock (entries)

        {
            return entries.FirstOrDefault(e => e.Id == id && !e.Restored) ??
                            throw new StudioXException("CHECKPOINT_MISSING", "检查点已恢复、过期或不属于本次工程会话。");
        }
    }

    internal async Task RestoreAsync(string id, Func<Task> requireSaved, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var entry = Find(id);
            // 先核对整个写集，再次确认审批等待期间没有未保存草稿。首个落盘动作之后完成提交或反向补偿。
            await Task.Run(() =>
            {
                if (ManifestHash() != entry.Manifest)
                {
                    throw Conflict(".studiox/project.json");
                }
                foreach (var file in entry.Files)
                {
                    token.ThrowIfCancellationRequested();
                    Check(file.Path, file.After);
                }
            }, token).ConfigureAwait(false);
            await requireSaved().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            using var lease = services.Builds.AcquireMaintenance(token);
            if (services.Debugger.IsActive)

            {
                throw new StudioXException("CHECKPOINT_BUSY", "调试会话正在使用工程，请先停止调试。");
            }
            await Task.Run(() =>
            {
                if (!ReferenceEquals(Find(id), entry) || ManifestHash() != entry.Manifest)
                {
                    throw Conflict(".studiox/project.json");
                }
                if (entry.Files.Any(f => f.Path == GraphicalSources.RelativePath))
                {
                    GraphicalSources.InvalidateBuild(project);
                }
                ApplyBatch(entry.Files.Select(f => new ProjectFileDelta(f.Path, f.After, f.Before)), null);
                lock (entries)
                {
                    entry.Restored = true;
                }
            }, token).ConfigureAwait(false);
            Changed?.Invoke();
        }
        finally
        {
            gate.Release();
        }
    }

    // 调用方已取得工程维护租约，并验证了域内配置。只在完整发布后写入一条可恢复的记录。
    internal void Commit(string tool, IReadOnlyList<ProjectFileDelta> files, Action? onPublished, CancellationToken token)
    {
        if (files.Count == 0)
        {
            return;
        }
        var capture = Capture(tool);
        ValidateSizeAndPaths(files);
        foreach (var file in files)
        {
            Check(file.Path, file.Before);
        }
        token.ThrowIfCancellationRequested();
        ApplyBatch(files, onPublished);
        capture(files);
    }

    private static void ValidateSizeAndPaths(IReadOnlyList<ProjectFileDelta> files)
    {
        if (files.Sum(f => (long)(f.Before?.Length ?? 0) + (f.After?.Length ?? 0)) > Budget ||
            files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)

        {
            throw new StudioXException("CHECKPOINT_LIMIT", "无法完整记录本次文件变更，已拒绝提交。");
        }
    }

    private void ApplyBatch(IEnumerable<ProjectFileDelta> files, Action? onPublished)
    {
        var applied = new Stack<ProjectFileDelta>();
        try
        {
            foreach (var file in files)
            {
                Replace(file.Path, file.Before, file.After);
                applied.Push(file);
            }
            onPublished?.Invoke();
        }
        catch (Exception error)
        {
            var failures = new List<Exception> { error };
            foreach (var file in applied)
            {
                try
                {
                    Replace(file.Path, file.After, file.Before);
                }
                catch (Exception rollback)
                {
                    failures.Add(rollback);
                }
            }
            if (failures.Count > 1)
            {
                throw new AggregateException("提交中遇到并发改动，部分文件需要人工核对。", failures);
            }
            throw;
        }
    }

    private static StudioXException Conflict(string path) =>
        new("CHECKPOINT_CONFLICT", path + " 已变化或只读，拒绝覆盖。");

    private string Check(string relative, byte[]? expected)
    {
        var path = PathBoundary.Resolve(project, relative);
        if (Directory.Exists(path) || File.Exists(path) != (expected is not null))
        {
            throw Conflict(relative);
        }
        if (expected != null)
        {
            var info = new FileInfo(path);
            if (info.IsReadOnly || info.Length != expected.Length)
            {
                throw Conflict(relative);
            }
            using var stream = File.OpenRead(path);
            if (!SHA256.HashData(stream).AsSpan().SequenceEqual(SHA256.HashData(expected)))
            {
                throw Conflict(relative);
            }
        }
        return path;
    }

    private void Replace(string relative, byte[]? expected, byte[]? desired)
    {
        var path = PathBoundary.Resolve(project, relative);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        var displaced = relative + ".tmp-" + Guid.NewGuid().ToString("N");
        var backup = PathBoundary.Resolve(project, displaced);
        try
        {
            if (desired != null)
            {
                using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                output.Write(desired);
            }
            Check(relative, expected);
            if (expected is null)
            {
                File.Move(temporary, path);
                return;
            }
            // 取回实际被替换的原件，防止哈希检查后外部编辑刚好抢先落盘。冲突时绝不清理该原件。
            if (desired == null)
            {
                File.Move(path, backup);
            }
            else
            {
                File.Replace(temporary, path, backup);
            }
            try
            {
                Check(displaced, expected);
                File.Delete(backup);
            }
            catch (Exception mismatch)
            {
                try
                {
                    if (desired == null)
                    {
                        File.Move(backup, path);
                    }
                    else
                    {
                        File.Replace(backup, Check(relative, desired), null);
                    }
                }
                catch (Exception conflict)
                {
                    throw new AggregateException($"恢复期间检测到外部修改，请核对原件 {backup}。", mismatch, conflict);
                }
                throw Conflict(relative);
            }
        }
        finally
        {
            if (desired != null && File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
