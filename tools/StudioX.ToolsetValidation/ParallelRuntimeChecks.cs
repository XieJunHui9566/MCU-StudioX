using System.Diagnostics;
using System.Text.Json;
using StudioX.Engine;

internal static class ParallelRuntimeChecks
{
    // 使用同一个目录服务，统计从首次请求到全部完成的墙钟时间。只校验文件，不启动组件程序。
    internal static async Task RunAsync(string root, string[] components)
    {
        if (components.Length < 6 || components.Length % 3 != 0)

        {
            throw new ArgumentException("Use --parallel-runtime <toolsets> <id> <version> <compiler> <id> <version> <compiler> ...");
        }
        var specs = components.Chunk(3).ToArray();
        if (specs.Select(s => (s[0], s[1])).Distinct().Count() != specs.Length)

        {
            throw new ArgumentException("Provide distinct toolsets.");
        }
        var catalog = new ToolsetCatalog(root);
        string[]? fingerprints = null;
        foreach (var phase in new[] { "full", "cached" })
        {
            var clock = Stopwatch.StartNew();
            var measurements = await Task.WhenAll(specs.Select(async spec =>
            {
                var full = 0;
                var cached = 0;
                var started = -1L;
                var progress = new InlineProgress(line =>
                {
                    if (line.StartsWith("完整校验", StringComparison.Ordinal))
                    {
                        started = clock.ElapsedMilliseconds;
                        ++full;
                    }
                    if (line.Contains("复用", StringComparison.Ordinal))
                    {
                        ++cached;
                    }
                });
                var result = await catalog.ResolveAsync(spec[0], spec[1], spec[2], progress: progress);
                if (phase == "full" ? full != 1 || cached != 0 : full != 0 || cached != 1)

                {
                    throw new InvalidOperationException("Unexpected verification phase for " + spec[0]);
                }
                return new
                {
                    result.Manifest.Id,
                    result.Manifest.Version,
                    files = result.Manifest.Sha256.Count,
                    result.Fingerprint,
                    hashStartMs = started,
                    doneMs = clock.ElapsedMilliseconds
                };
            }));
            clock.Stop();
            var hashes = measurements.Select(item => item.Fingerprint).ToArray();
            if (fingerprints is not null && !fingerprints.SequenceEqual(hashes))

            {
                throw new InvalidOperationException("Toolset changed during timing.");
            }
            fingerprints = hashes;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                phase,
                elapsedMs = clock.ElapsedMilliseconds,
                measurements
            }));
        }
    }
}
