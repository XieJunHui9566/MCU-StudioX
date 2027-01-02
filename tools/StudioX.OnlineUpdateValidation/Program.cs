namespace StudioX.OnlineUpdateValidation;

using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using StudioX.Application.Updates;
using StudioX.Updater;
using static StudioX.Updater.UpdateFiles;

internal static class Program
{
    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
        Console.WriteLine("PASS " + message);
    }

    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length > 0 && args[0].StartsWith("--live", StringComparison.Ordinal))

            {
                return await LiveUpdate.RunAsync(args);
            }
            if (args is ["--public"])
            {
                using var online = new OnlineUpdateFeed();
                var catalog = online.Verify(await online.FetchAsync(default));
                Console.WriteLine($"Verified public {catalog.Channel} #{catalog.Sequence}, items {catalog.Items.Length}, expiry {catalog.ExpiresAt:O}");
                return 0;
            }
            if (args is not [var installed, var candidate, var scratch])
            {
                throw new ArgumentException("安装目录 本机候选补丁 新建验证目录");
            }
            installed = Root(installed);
            var original = new ReleaseBaseline(installed);
            var payload = UpdatePackage.Read(candidate);
            _ = original.Validate(payload);
            if (Path.Exists(scratch) || !Path.IsPathFullyQualified(scratch))
            {
                throw new IOException("请提供独立的新建验证目录。");
            }
            var parent = Root(Path.GetDirectoryName(scratch)!);
            for (var dir = parent; dir != null; dir = Path.GetDirectoryName(dir))

            {
                if (File.Exists(At(dir, UpdateFiles.Index)) || File.Exists(At(dir, ".studiox/project.json")))

                {
                    throw new IOException("测试目录不能位于安装或用户工程目录中。");
                }
            }
            var area = Root(Directory.CreateDirectory(At(parent, Path.GetFileName(scratch))).FullName);
            await FeedTests.RunAsync(area);
            Handshake();
            var fixture = Directory.CreateDirectory(At(area, "fixture")).FullName;
            var publish = Directory.CreateDirectory(At(area, "publish")).FullName;
            var data = Directory.CreateDirectory(At(area, "test-data")).FullName;
            var changes = payload.Plan.Files.ToDictionary(f => f.Path);
            foreach (var name in original.Manifest.Paths.Append(UpdateFiles.Index))
            {
                var dest = At(fixture, name);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(At(installed, name), dest);
                if (name == UpdateFiles.Index || name == Release || name.StartsWith("docs/", StringComparison.Ordinal))
                {
                    continue;
                }
                var next = At(publish, name);
                Directory.CreateDirectory(Path.GetDirectoryName(next)!);
                if (changes.TryGetValue(name, out var f))
                {
                    WriteNew(next, payload.Blobs[f.After]);
                }
                else
                {
                    File.Copy(dest, next);
                }
            }
            var sentinel = RandomNumberGenerator.GetBytes(32);
            string[] retained = ["runtime/toolsets/test/file", "device-packs/project.pack", "工程/src/业务.c", "runtime/plugins/custom.txt"];
            foreach (var name in retained)
            {
                var dest = At(fixture, name);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                WriteNew(dest, sentinel);
            }
            var update = original.CreateDistribution(publish, new string('b', 40), 123);
            Require(update.Plan.Files.All(f => f.Path.EndsWith(".dll", StringComparison.Ordinal)), "only first-party assemblies");
            var package = At(area, "core.mcupdate");
            UpdatePackage.WriteDistribution(package, update);
            await ExerciseAsync(fixture, data, package, update.Plan);
            foreach (var name in retained)
            {
                RequireHash(At(fixture, name), Hash(sentinel));
            }
            RequireHash(At(installed, UpdateFiles.Index), original.Manifest.Fingerprint);
            Require(!Path.Exists(At(fixture, ".studiox-update")), "preserved installation, toolsets, packs, plugins, project; no pending transaction");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Handshake()
    {
        using var output = new StringWriter();
        var wait = TimeSpan.FromSeconds(2);
        UpdateRestart.Send(output, new StringReader("READY\n"), new(1, 1, new string('0', 64)), wait);
        Require(output.ToString().Contains("GO", StringComparison.Ordinal) &&
            RestartWorker.Confirm(new StringReader("GO\n"), new StringWriter(), wait) &&
            !RestartWorker.Confirm(new StringReader(""), new StringWriter(), wait), "READY/GO, reject interrupted handoff");
        using var veto = new StringWriter();
        try
        {
            UpdateRestart.Send(veto, new StringReader("failed\n"), new(1, 1, new string('0', 64)), wait);
            throw new InvalidOperationException("invalid handoff accepted");
        }
        catch (IOException)
        {
            Require(!veto.ToString().Contains("GO", StringComparison.Ordinal), "failed handoff cannot apply");
        }
    }

    private static async Task ExerciseAsync(string root, string data, string package, UpdatePlan plan)
    {
        var directory = At(data, "updates");
        var bytes = Read(package, 130 * 1024 * 1024);
        var hash = Hash(bytes);
        using var key = RSA.Create(3072);
        byte[] Sign(long sequence)
        {
            var now = DateTimeOffset.UtcNow;
            var item = new FeedItem(plan.Version, "win-x64", plan.Revision, plan.BaseHash, plan.TargetHash, hash, bytes.Length, "测试更新");
            var payload = JsonSerializer.SerializeToUtf8Bytes(new FeedCatalog(1, "preview", sequence, now.AddMinutes(-1), now.AddDays(2), [item]),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            byte[] signed = [.. "MCU-StudioX/online-feed/v1\n"u8, .. payload];
            var signature = key.SignData(signed, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                payload,
                signature
            });
        }
        var source = new MemorySource(Sign(2), hash, bytes);
        using var feed = new OnlineUpdateFeed(source, key.ExportSubjectPublicKeyInfoPem());
        using var service = new IdeUpdateService(root, data, feed);
        var progress = new Reports();
        var initial = await service.LoadAsync();
        Require(initial.AutoCheck && !initial.AutoDownload && !initial.Ready, "default check without automatic download");
        await service.SaveOptionsAsync(false, false, default);
        await service.CheckAsync(true, progress);
        Require(source.Requests == 0, "disabled checks do not access network");
        await service.SaveOptionsAsync(true, true, default);
        var state = await service.CheckAsync(true, progress);
        Require(state.Ready && state.Offer?.Revision == plan.Revision && source.Requests == 2 && progress.Transferred,
            "signed automatic check, progress and verified background download");
        await service.CheckAsync(true, progress);
        Require(source.Requests == 2, "daily check deduplication");
        source.Catalog = Sign(1);
        try
        {
            await service.CheckAsync(false, progress);
            throw new InvalidOperationException("old catalog accepted");
        }
        catch (InvalidDataException)
        {
            Require((await service.LoadAsync()).Ready, "reject replay, retain authenticated cache");
        }

        using (var staged = RestartWorkerFiles.Prepare(root, directory, default))

        {
            using (var attached = RestartWorkerFiles.Attach(root, directory))

            {
                Require(File.Exists(attached.Executable) && File.Exists(At(attached.DirectoryPath, "hostfxr.dll")), "self-contained worker staged and pinned");
            }
        }

        var path = OnlineUpdateFeed.PackagePath(directory, hash);
        var changed = bytes.ToArray();
        changed[^4] ^= 1;
        File.WriteAllBytes(path, changed);
        try
        {
            IdeUpdateService.ApplyVerified(root, directory, hash, feed, (_, _) => throw new InvalidOperationException());
            throw new InvalidOperationException("modified archive accepted");
        }
        catch (InvalidDataException)
        {
            Require(!(await service.LoadAsync()).Ready, "check again at restart after cache tampering");
        }
        Require((await service.DownloadAsync(progress)).Ready, "manual re-download after tampering");

        var baseline = new ReleaseBaseline(root);
        var restarted = 0;
        void Restart(string exe)
        {
            if (exe != At(root, "MCU StudioX.exe"))
            {
                throw new IOException("wrong restart");
            }
            restarted++;
        }
        bool failedStartup = false;
        var rc = UpdateRestart.ApplyAndRestart(root, directory, hash, (r, d, h) =>
            IdeUpdateService.ApplyVerified(r, d, h, feed, (target, _) =>
            {
                failedStartup = new ReleaseBaseline(target).CoreHash == plan.TargetHash;
                throw new IOException("模拟新版本启动失败");
            }), Restart);
        Require(rc == 1 && failedStartup && restarted == 1 && new ReleaseBaseline(root).Manifest.Fingerprint == baseline.Manifest.Fingerprint,
            "simulated startup failure restores original manifest and permits old desktop restart");

        rc = UpdateRestart.ApplyAndRestart(root, directory, hash, (r, d, h) =>
            IdeUpdateService.ApplyVerified(r, d, h, feed, StartupProbe.Run), Restart);
        var current = new ReleaseBaseline(root);
        Require(rc == 0 && restarted == 2 && current.CoreHash == plan.TargetHash && current.OnlineRevision == plan.Revision &&
            current.LocalRevision == baseline.LocalRevision + 1, "offline install, real desktop smoke and successful restart request");
        var final = await service.LoadAsync();
        Require(!final.Ready && final.Offer == null && final.LastResult?.Contains("成功", StringComparison.Ordinal) == true,
            "no second install, last result available");
    }

    private sealed class Reports : IProgress<IdeUpdateProgress>
    {
        internal bool Transferred;
        public void Report(IdeUpdateProgress value) => Transferred |= value.Received > 0 && value.Total == value.Received;
    }

    private sealed class MemorySource(byte[] catalog, string hash, byte[] bytes) : HttpMessageHandler
    {
        internal byte[] Catalog = catalog;
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests++;
            var name = request.RequestUri!.Segments[^1];
            var data = name == "preview.json" ? Catalog : name == hash + ".mcupdate" ? bytes : throw new IOException("invalid URL");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }
    }
}
