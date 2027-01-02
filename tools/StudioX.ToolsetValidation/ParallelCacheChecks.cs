using StudioX.Engine;
using StudioX.Foundation;

internal static class ParallelCacheChecks
{
    internal static async Task RunAsync(string root, ToolsetManifest first, Dictionary<string, byte[]> contents, List<string> passed)
    {
        var tools = Path.Combine(root, "toolsets");
        var other = first with
        {
            Id = "test.second"
        };
        var otherRoot = Path.Combine(tools, other.Id, other.Version);
        foreach (var (relative, bytes) in contents)
        {
            var path = PathBoundary.Resolve(otherRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes);
        }
        await JsonStore.WriteAsync(Path.Combine(otherRoot, "toolset.json"), other);
        var data = Path.Combine(root, "activation");
        Directory.CreateDirectory(data);
        var catalog = new ToolsetCatalog(tools, data);
        var limit = TimeSpan.FromSeconds(15);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var fullPasses = 0;
        var progress = new InlineProgress(line =>
        {
            if (!line.StartsWith("完整校验", StringComparison.Ordinal))
            {
                return;
            }
            if (Interlocked.Increment(ref fullPasses) != 1)
            {
                return;
            }
            entered.SetResult();
            if (!release.Wait(limit + limit))
            {
                throw new TimeoutException("Owner was never released.");
            }
        });
        Task<ResolvedToolset> Resolve(ToolsetManifest item, CancellationToken token = default, bool force = false) =>
            catalog.ResolveAsync(item.Id, item.Version, item.CompilerId, token, force, item == first ? progress : null);
        void Check(bool ok, string name)
        {
            if (!ok)
            {
                throw new InvalidOperationException(name);
            }
            passed.Add(name);
        }
        async Task Expect(string code, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (StudioXException error) when (error.Code == code)
            {
                passed.Add("parallel validation rejected " + code);
                return;
            }
            throw new InvalidOperationException("Expected " + code);
        }

        // 用已进入的同步进度回调制造确定的等待窗口，不把磁盘速度或线程调度耗时当作并发证据。
        var owner = Resolve(first);
        await entered.Task.WaitAsync(limit);
        var peers = Enumerable.Range(0, 4).Select(_ => Resolve(first)).ToArray();
        var independent = Resolve(other);
        try
        {
            using var cancellation = new CancellationTokenSource();
            var waiting = Resolve(first, cancellation.Token);
            // 单逻辑处理器只分配一个组件名额。仅在具备并行预算时要求另一组件先完成。
            if (Environment.ProcessorCount > 1)
            {
                var second = await independent.WaitAsync(limit);
                Check(!owner.IsCompleted && peers.All(p => !p.IsCompleted) && second.Manifest.Id == other.Id,
                    "independent toolset finishes while same-root callers wait");
            }
            cancellation.Cancel();
            try
            {
                await waiting.WaitAsync(limit);
            }
            catch (OperationCanceledException)
            {
            }
            Check(waiting.IsCanceled && !owner.IsCompleted, "waiting caller cancels independently");
            await Expect("TOOLS_BUSY", () => catalog.SetEnabledAsync(first.Id, first.Version, false));
        }
        finally
        {
            release.Set();
        }
        var results = await Task.WhenAll(peers.Prepend(owner)).WaitAsync(limit);
        var otherResult = await independent.WaitAsync(limit);
        Check(fullPasses == 1 && results.All(r => r.Fingerprint == results[0].Fingerprint),
            "concurrent callers share one full verification of the same component");
        results[0].Manifest.Sha256.Clear();
        Check(results.Skip(1).All(r => r.Manifest.Sha256.Count == contents.Count) &&
            otherResult.Manifest.Sha256.Count == contents.Count, "parallel results own separate manifest dictionaries");

        await catalog.SetEnabledAsync(other.Id, other.Version, false);
        await Expect("TOOLSET_DISABLED", () => Resolve(other));
        await catalog.SetEnabledAsync(other.Id, other.Version, true);
        var file = Path.Combine(otherRoot, "support", "runtime.dll");
        await File.AppendAllTextAsync(file, "changed");
        await Task.WhenAll(Expect("TOOL_HASH", () => Resolve(other)), Resolve(first));
        Check(fullPasses == 1, "failed verification cannot evict a different component");
        await File.WriteAllBytesAsync(file, contents["support/runtime.dll"]);
        await Task.WhenAll(Resolve(other), Resolve(first, force: true));
        Check(fullPasses == 2, "manual verification still reads all files after concurrent requests");

        StudioX.Packages.DevelopmentComponentRequirement[] needs =
            [new(other.Id, other.Version, other.CompilerId), new(first.Id, first.Version, first.CompilerId)];
        var pins = new Dictionary<string, string> { [other.Id] = otherResult.Fingerprint, [first.Id] = results[0].Fingerprint };
        var reports = new List<string>();
        using (var group = await catalog.OpenComponentsAsync(needs, pins, default, new InlineProgress(reports.Add), forceVerification: true))
        {
            Check(group.Tools.Select(t => t.Manifest.Id).SequenceEqual(needs.Select(t => t.Id)) &&
                reports.Count(text => text.StartsWith("完整校验", StringComparison.Ordinal)) == 2,
                "forced group verification returns in declaration order");
            await Expect("TOOLS_BUSY", () => catalog.SetEnabledAsync(other.Id, other.Version, false));
        }
        pins[first.Id] = new string('0', 64);
        await Expect("TOOLCHAIN_LOCK", () => catalog.OpenComponentsAsync(needs, pins, default));
        await catalog.SetEnabledAsync(other.Id, other.Version, false);
        await Expect("TOOLSET_DISABLED", () => catalog.OpenComponentsAsync(needs.Reverse().ToArray(), pins, default));
        await catalog.SetEnabledAsync(other.Id, other.Version, true);
        using var exclusive = ToolUsageLease.Acquire(Path.Combine(tools, first.Id, first.Version), maintenance: true);
        passed.Add("failed group verification released all leases");
    }
}
