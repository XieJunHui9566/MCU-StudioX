namespace StudioX.Application.Updates;

using System.Text.Json;
using StudioX.Updater;
using static StudioX.Updater.UpdateFiles;

/// <summary>网络、摘要计算和重启准备都离开 UI 线程。只有用户确认关闭后才交接给独立进程。</summary>
public sealed class IdeUpdateService : IDisposable
{
    private readonly string root;
    private readonly string directory;
    private readonly OnlineUpdateFeed feed;
    private readonly SemaphoreSlim access = new(1, 1);
    private UpdateRestart? restart;

    public IdeUpdateService(string dataDirectory)
        : this(AppContext.BaseDirectory, dataDirectory, new OnlineUpdateFeed())
    {
    }

    internal IdeUpdateService(string installation, string dataDirectory, OnlineUpdateFeed source)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installation));
        directory = Path.Combine(Path.GetFullPath(dataDirectory), "updates");
        feed = source;
    }

    private Task<T> ExecuteAsync<T>(Func<UpdateCache, Task<T>> run, CancellationToken token) => Task.Run(async () =>
    {
        await access.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await run(new UpdateCache(directory)).ConfigureAwait(false);
        }
        finally
        {
            access.Release();
        }
    }, token);

    public Task<IdeUpdateState> LoadAsync(CancellationToken token = default) =>
        ExecuteAsync(cache => Task.FromResult(View(cache, cache.Load())), token);

    public Task<IdeUpdateState> SaveOptionsAsync(bool autoCheck, bool autoDownload, CancellationToken token = default) =>
        ExecuteAsync(async cache =>
        {
            var settings = await cache.ChangeAsync(s => s with { AutoCheck = autoCheck, AutoDownload = autoDownload }, token);
            return View(cache, settings);
        }, token);

    public Task<IdeUpdateState> CheckAsync(bool automatic, IProgress<IdeUpdateProgress> progress, CancellationToken token = default) =>
        ExecuteAsync(async cache =>
        {
            if (!Installed())
            {
                return View(cache, cache.Load());
            }
            var now = DateTimeOffset.UtcNow;
            bool due = false;
            var settings = await cache.ChangeAsync(s =>
            {
                // 成功后一天内不再自动请求，网络失败也不在每次启动时重复访问。
                due = !automatic || s.AutoCheck && !Recent(s.LastChecked, 24) && !Recent(s.LastAttempt, 6);
                return due ? s with
                {
                    LastAttempt = now
                } : s;
            }, token);
            if (!due)
            {
                return View(cache, settings);
            }
            progress.Report(new("正在检查 IDE 更新…", 0, 0));
            var raw = await feed.FetchAsync(token);
            var catalog = feed.Verify(raw);
            settings = await cache.AcceptAsync(catalog, raw, token);
            var selected = Find(catalog, root);
            if (automatic && settings.AutoDownload && selected != null)

            {
                return await DownloadCoreAsync(cache, settings, selected, progress, token);
            }
            return View(cache, settings, catalog, selected);

            bool Recent(DateTimeOffset? date, int hours) => date <= now && date > now.AddHours(-hours);
        }, token);

    public Task<IdeUpdateState> DownloadAsync(IProgress<IdeUpdateProgress> progress, CancellationToken token = default) =>
        ExecuteAsync(async cache =>
        {
            var settings = cache.Load();
            var selected = Find(cache.Verified(feed, settings), root) ?? throw new InvalidDataException("没有匹配的更新，请重新检查。");
            return await DownloadCoreAsync(cache, settings, selected, progress, token);
        }, token);

    private async Task<IdeUpdateState> DownloadCoreAsync(UpdateCache cache, UpdateCache.Settings settings, FeedItem item,
        IProgress<IdeUpdateProgress> progress, CancellationToken token)
    {
        await feed.DownloadAsync(item, directory, progress, token);
        token.ThrowIfCancellationRequested();
        progress.Report(new("正在核对更新内容和安装基线…", item.Size, item.Size));
        _ = VerifyReady(root, cache, feed, item.Sha256);
        token.ThrowIfCancellationRequested();
        cache.Retire(item.Sha256);
        return State(cache, settings, "下载完成，可重启更新。", item, true);
    }

    public Task PrepareRestartAsync(CancellationToken token = default) =>
        ExecuteAsync(cache =>
        {
            CancelRestart();
            var item = Find(cache.Verified(feed, cache.Load()), root) ?? throw new IOException("没有匹配的更新。");
            _ = VerifyReady(root, cache, feed, item.Sha256);
            token.ThrowIfCancellationRequested();
            var next = UpdateRestart.Prepare(root, directory, item.Sha256, token);
            Interlocked.Exchange(ref restart, next)?.Dispose();
            if (token.IsCancellationRequested)
            {
                CancelRestart();
            }
            token.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        }, token);

    public void CancelRestart() => Interlocked.Exchange(ref restart, null)?.Dispose();

    public void StartRestart()
    {
        using var ready = Interlocked.Exchange(ref restart, null) ?? throw new IOException("尚未完成更新准备。");
        ready.Start();
    }

    // 由独立 CLI 在旧进程完全退出后再次核对。重启不依赖网络，命令行也不能指定服务器或公钥。
    internal static void ApplyPrepared(string root, string updatesDirectory, string packageHash)
    {
        using var source = new OnlineUpdateFeed();
        ApplyVerified(root, updatesDirectory, packageHash, source, StartupProbe.Run);
    }

    internal static void ApplyVerified(string root, string updatesDirectory, string packageHash, OnlineUpdateFeed source,
        Action<string, string> probe, LocalUpdateKey? isolatedKey = null)
    {
        var cache = new UpdateCache(updatesDirectory);
        using var guard = new FileStream(At(cache.Location, "online.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var key = isolatedKey ?? new LocalUpdateKey();
        var transaction = new UpdateTransaction(probe, key);
        if (Path.Exists(At(root, Pending)))
        {
            transaction.Recover(root);
        }
        var payload = VerifyReady(root, cache, source, packageHash);
        // 保留第一阶段恢复协议。临时本机补丁只包含已由目录认证的程序与本机生成的发行信息。
        var local = At(cache.Location, $"apply-{Guid.NewGuid():N}.mcupdate");
        UpdatePackage.Write(local, payload, key);
        try
        {
            transaction.Apply(root, local);
        }
        finally
        {
            try
            {
                File.Delete(local);
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine(error);
            }
        }
    }

    private static UpdatePayload VerifyReady(string root, UpdateCache cache, OnlineUpdateFeed feed, string digest)
    {
        var catalog = cache.Verified(feed, cache.Load());
        var baseline = new ReleaseBaseline(Root(root));
        var item = Match(catalog, baseline);
        if (item == null || item.Sha256 != digest)
        {
            throw new InvalidDataException("更新已撤回、已过期或不再匹配本机。");
        }
        var package = OnlineUpdateFeed.PackagePath(cache.Location, digest);
        if (new FileInfo(package).Length != item.Size)
        {
            throw new InvalidDataException("更新文件不完整，请重新下载。");
        }
        var payload = UpdatePackage.ReadDistribution(package, item.Sha256);
        var plan = payload.Plan;
        if (plan.TargetHash != item.TargetHash || plan.BaseHash != item.BaseHash || plan.Version != item.Version ||
            plan.Revision != item.Revision)
        {
            throw new InvalidDataException("补丁与签名目录声明的修订或程序摘要不符。");
        }
        return baseline.Localize(payload);
    }

    private bool Installed() => File.Exists(At(root, Release)) && File.Exists(At(root, UpdateFiles.Index))
        && !Path.Exists(At(root, Pending)) && !Path.Exists(At(root, ".studiox/project.json"));

    private static FeedItem? Find(FeedCatalog catalog, string installation) =>
        catalog.Items.Length == 0 ? null : Match(catalog, new ReleaseBaseline(Root(installation)));

    private static FeedItem? Match(FeedCatalog catalog, ReleaseBaseline baseline)
    {
        if (catalog.Channel != baseline.Channel)
        {
            return null;
        }
        var hash = baseline.CoreHash;
        return catalog.Items.SingleOrDefault(e => e.BaseHash == hash && e.Version == baseline.ProductVersion &&
            e.Revision > baseline.OnlineRevision && e.Platform == "win-x64");
    }

    private IdeUpdateState View(UpdateCache cache, UpdateCache.Settings settings, FeedCatalog? known = null, FeedItem? selected = null)
    {
        if (!Installed())
        {
            return State(cache, settings, "当前目录不是可更新的正式安装。");
        }
        if (settings.Catalog == null)
        {
            return State(cache, settings, "尚未检查 IDE 更新。");
        }
        FeedCatalog catalog;
        try
        {
            catalog = known ?? cache.Verified(feed, settings);
        }
        catch (InvalidDataException error)
        {
            return State(cache, settings, error.Message + " 请重新检查。");
        }
        var item = known != null ? selected : Find(catalog, root);
        if (item == null)
        {
            return State(cache, settings, "当前安装没有可用的增量更新。");
        }
        var package = OnlineUpdateFeed.PackagePath(directory, item.Sha256);
        if (File.Exists(package))
        {
            try
            {
                _ = VerifyReady(root, cache, feed, item.Sha256);
                return State(cache, settings, "已下载并校验，可重启更新。", item, true);
            }
            catch (InvalidDataException error)
            {
                return State(cache, settings, error.Message + " 请重新下载。", item);
            }
        }
        return State(cache, settings, "有可用的 IDE 更新。", item);
    }

    private IdeUpdateState State(UpdateCache cache, UpdateCache.Settings settings, string message,
        FeedItem? item = null, bool ready = false)
    {
        var version = "—";
        long revision = 0;
        if (Installed())
        {
            using var info = JsonDocument.Parse(Read(At(root, Release), 1024 * 1024));
            version = info.RootElement.GetProperty("version").GetString()!;
            if (info.RootElement.TryGetProperty("localRevision", out var number))
            {
                revision = number.GetInt64();
            }
        }
        return new(version, revision, settings.AutoCheck, settings.AutoDownload, settings.LastChecked, message,
            cache.LastResult(), item == null ? null : new(item.Revision, item.Size, item.Notes), ready);
    }

    public void Dispose()
    {
        CancelRestart();
        feed.Dispose();
    }
}
