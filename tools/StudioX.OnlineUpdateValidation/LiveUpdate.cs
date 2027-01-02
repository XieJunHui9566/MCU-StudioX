namespace StudioX.OnlineUpdateValidation;

using System.Diagnostics;
using System.Net;
using System.Text.Json;
using StudioX.Application.Updates;
using StudioX.Updater;
using static StudioX.Updater.UpdateFiles;

/// <summary>真实发行目录和已签名更新的隔离验收。预发布模式只替换 HTTP 传输，不更换发布公钥。</summary>
internal static partial class LiveUpdate
{
    private static readonly string[] Sentinels =
    [
        "fixture/runtime/toolsets/.live-check", "fixture/runtime/plugins/.live-check",
        "fixture/device-packs/.live-check", "fixture/用户工程/src/业务.c", "data/个人设置.live-check"
    ];

    private sealed record Run(Guid Id, int Owner, long StartedUtc, string BaseHash, string TargetHash, string PackageHash);

    internal static async Task<int> RunAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }
        return args switch
        {
            ["--live", var source, var area] => await ValidateAsync(source, area, null),
            ["--live-preview", var source, var area, var preview] => await ValidateAsync(source, area, Root(preview)),
            ["--live-parent"] => Child(worker: false),
            ["--live-worker"] => Child(worker: true),
            _ => throw new ArgumentException("--live <已安装目录> <全新隔离目录> 或 --live-preview <已安装目录> <全新隔离目录> <签名目录>")
        };
    }

    private static void Ensure(bool ok, string message)
    {
        if (!ok)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void Record(string directory, string name, object value) =>
        WriteNew(At(directory, name), JsonSerializer.SerializeToUtf8Bytes(value));

    private static string NewArea(string path)
    {
        Ensure(Path.IsPathFullyQualified(path) && !Path.Exists(path), "必须使用全新的本机隔离目录。");
        var parent = Root(Path.GetDirectoryName(path)!);
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCUStudioX");
        for (var dir = parent; dir != null; dir = Path.GetDirectoryName(dir))

        {
            if (dir.Equals(data, StringComparison.OrdinalIgnoreCase) || File.Exists(At(dir, UpdateFiles.Index)) ||
                            File.Exists(At(dir, ".studiox/project.json")))

            {
                throw new IOException("不能在安装、用户数据或工程目录内运行隔离验收。");
            }
        }
        var destination = At(parent, Path.GetFileName(path));
        Ensure(!destination.Equals(data, StringComparison.OrdinalIgnoreCase), "不能使用正式用户数据目录。");
        return Root(Directory.CreateDirectory(destination).FullName);
    }

    private static async Task<int> ValidateAsync(string source, string destination, string? preview)
    {
        source = Root(source);
        Ensure(!Path.Exists(At(source, Pending)), "源安装有未结束的更新。");
        var original = new ReleaseBaseline(source);
        var area = NewArea(destination);
        var fixture = Directory.CreateDirectory(At(area, "fixture")).FullName;
        var data = Directory.CreateDirectory(At(area, "data")).FullName;
        var updates = At(data, "updates");
        var id = Guid.NewGuid();
        using var marker = new Mutex(false, Marker(id), out var created);
        Ensure(created, "隔离会话标识冲突。");
        foreach (var name in original.Manifest.Paths.Append(UpdateFiles.Index))
        {
            var path = At(fixture, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(At(source, name), path);
            RequireHash(path, name == UpdateFiles.Index ? original.Manifest.Fingerprint : original.Manifest.Digest(name));
        }
        foreach (var name in Sentinels)
        {
            var path = At(area, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            WriteNew(path, id.ToByteArray());
        }

        using var feed = new OnlineUpdateFeed(preview == null ? null : new PreviewTransport(preview));
        using var service = new IdeUpdateService(fixture, data, feed);
        await service.SaveOptionsAsync(autoCheck: true, autoDownload: true);
        var state = await service.CheckAsync(automatic: true, new ProgressLog());
        Ensure(state.Ready && state.LastChecked != null && state.Offer != null, $"自动检查未得到匹配的就绪更新。{state.Message}");
        var cache = new UpdateCache(updates);
        var catalog = cache.Verified(feed, cache.Load());
        var core = original.CoreHash;
        var item = catalog.Items.Single(i => i.BaseHash == core && i.Revision == state.Offer!.Revision && i.Version == original.ProductVersion);
        var package = OnlineUpdateFeed.PackagePath(updates, item.Sha256);
        var downloaded = UpdatePackage.ReadDistribution(package, item.Sha256);
        var expected = original.Localize(downloaded).Plan;
        var settingsHash = HashFile(At(updates, "online.json"));
        using var owner = Process.GetCurrentProcess();
        var run = new Run(id, owner.Id, Started(owner), original.Manifest.Fingerprint, expected.TargetHash, item.Sha256);
        Record(area, "run.json", run);
        Record(area, "download.json", new
        {
            transport = preview == null ? "https" : "signed-preview",
            catalog.Sequence,
            catalog.Channel,
            catalog.ExpiresAt,
            item.Size,
            item.Sha256,
            item.BaseHash,
            item.TargetHash,
            item.Revision,
            settingsHash,
            state.LastChecked
        });
        Console.WriteLine($"PASS 自动下载与正式签名校验，修订 {item.Revision}，{item.Size:N0} 字节。");

        foreach (var phase in new[] { "rollback", "success" })
        {
            var stage = Directory.CreateDirectory(At(area, phase)).FullName;
            await RunPhaseAsync(stage, run);
            bool applied = phase == "success";
            var installed = new ReleaseBaseline(fixture);
            Ensure(installed.Manifest.Fingerprint == (applied ? run.TargetHash : run.BaseHash) &&
                installed.CoreHash == (applied ? item.TargetHash : item.BaseHash) &&
                installed.LocalRevision == original.LocalRevision + (applied ? 1 : 0) &&
                installed.OnlineRevision == (applied ? item.Revision : original.OnlineRevision), "安装清单或修订号不符合预期。");
            foreach (var name in installed.Manifest.Paths)
            {
                RequireHash(At(fixture, name), installed.Manifest.Digest(name));
            }
            foreach (var name in Sentinels)
            {
                RequireHash(At(area, name), Hash(id.ToByteArray()));
            }
            RequireHash(At(source, UpdateFiles.Index), run.BaseHash);
            RequireHash(package, run.PackageHash);
            RequireHash(At(updates, "online.json"), settingsHash);
            Ensure(!Path.Exists(At(fixture, ".studiox-update")) && !Directory.EnumerateFiles(updates, "*.partial").Any() &&
                !Directory.EnumerateFiles(updates, "apply-*.mcupdate").Any(), "事务目录或临时补丁残留。");
            var current = await service.LoadAsync();
            Ensure(current.LastResult != null && current.Ready == !applied && (current.Offer == null) == applied,
                "更新后重新读取的缓存状态不正确。");
            Record(stage, "verified.json", new
            {
                phase,
                installed.CoreHash,
                installed.LocalRevision,
                installed.OnlineRevision,
                installed.Manifest.Fingerprint,
                current.LastResult,
                checkedFiles = installed.Manifest.Paths.Count(),
                sentinels = Sentinels
            });
            Console.WriteLine($"PASS {phase} 交接、退出、启动、逐文件校验与用户数据保留。");
        }
        return 0;
    }

    private sealed class ProgressLog : IProgress<IdeUpdateProgress>
    {
        private string? last;
        public void Report(IdeUpdateProgress value)
        {
            if (last != value.Message)
            {
                Console.WriteLine(value.Message);
            }
            last = value.Message;
        }
    }

    private sealed class PreviewTransport(string root) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            if (request.Method != HttpMethod.Get || name != "preview.json" &&
                !(name.EndsWith(".mcupdate", StringComparison.Ordinal) && FeedVerification.IsDigest(Path.GetFileNameWithoutExtension(name))))

            {
                throw new InvalidDataException("预发布目录只接受签名清单和按摘要命名的补丁。");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StreamContent(File.OpenRead(At(root, name)))
            });
        }
    }
}
