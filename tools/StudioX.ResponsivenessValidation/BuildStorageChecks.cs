using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;

internal static class BuildStorageChecks
{
    internal static async Task RunAsync(string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("需要新的验证目录。");
        }
        Directory.CreateDirectory(Path.Combine(output, "build-history"));
        var project = Path.Combine(output, "工程");
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(project.ToUpperInvariant())));
        var path = Path.Combine(output, "build-history", key + ".json");
        var history = new BuildHistoryService(output, new());
        var results = new List<string>();
        static void Check(bool ok, string label)
        {
            if (!ok)
            {
                throw new InvalidOperationException(label);
            }
            Console.WriteLine("PASS " + label);
        }
        async Task Measure(string label, Func<Task> run)
        {
            var before = GC.GetTotalAllocatedBytes(true);
            var elapsed = Stopwatch.StartNew();
            await run();
            var bytes = GC.GetTotalAllocatedBytes(true) - before;
            var size = Directory.EnumerateFiles(Path.Combine(output, "build-history"), "*", SearchOption.AllDirectories)
                .Sum(file => new FileInfo(file).Length);
            results.Add($"{label}: {elapsed.Elapsed.TotalMilliseconds:F2} ms / {bytes} allocated / {size} stored bytes");
            Console.WriteLine(results[^1]);
        }

        const int count = 10000;
        var map = new StringBuilder(" .text.discarded 0x00 0x01 ignored.o\nLinker script and memory map\n");
        var ninja = new StringBuilder("# ninja log v5\n");
        for (var i = 0; i < count; i++)
        {
            map.Append($" .text.method_{i}\r\n                0x08000100 0x{i % 64 + 1:x} build/modules/long_subdirectory_{i % 100}/source_{i % 700}.c.obj\r\n")
                .Append("                0x08000100              symbol\n");
            ninja.Append($"0\t{i + 3}\t1\tbuild/file_{i % 1700}.o\tabcde\r\n");
        }
        var input = map.ToString();
        var steps = ninja.ToString();
        IReadOnlyList<BuildContribution> symbols = [];
        IReadOnlyList<CompilationTiming> timings = [];
        await Measure("parse", () =>
        {
            symbols = BuildDetailAnalyzer.ParseMap(input);
            timings = BuildDetailAnalyzer.ParseNinjaLog(steps);
            return Task.CompletedTask;
        });
        Check(symbols.Count == count && symbols[0].Bytes == 64 && timings.Count == 100 && timings[0].Milliseconds == count + 2,
            "MAP and Ninja retain wrapped sections and latest object timings");
        var manifest = new ProjectManifest(1, "中文工程", "test", "1", "", "STM32F407ZG", "hal", "arm.gnu", "1", "gcc");
        var details = new BuildDetails(manifest, "stamp", "image", symbols, timings);
        var memory = new BuildMemoryReport([new("firmware", "Debug", DateTime.UtcNow, [new("FLASH", 0, 1024, 100)])], "fixture");
        BuildHistorySnapshot Sample(int index) => new(index.ToString(), DateTimeOffset.UnixEpoch.AddMinutes(index),
            details with
            {
                SourceStamp = $"stamp-{index}"
            }, memory, index);
        var legacy = Enumerable.Range(0, 20).Select(Sample).ToArray();
        await JsonStore.WriteAsync(path, legacy);
        var store = new BuildHistoryStore(output);
        var oldSize = new FileInfo(path).Length;
        await Measure("legacy list", async () => Check((await history.SummariesAsync(project)).Count == 20, "legacy list"));
        Check(new FileInfo(path).Length == oldSize, "legacy list is read-only");
        await Measure("first save", () => store.AppendAsync(project, Sample(20), default));
        await Measure("append", () => store.AppendAsync(project, Sample(21), default));
        Check(new FileInfo(path).Length < oldSize / 10, "identical MAP tables share compressed storage");
        IReadOnlyList<BuildHistorySummary> menu = [];
        await Measure("list", async () => menu = await history.SummariesAsync(project));
        Check(menu.Count == 20 && menu[0].Id == "2" && menu[^1].Id == "21" &&
            menu[0].DisplayName == legacy[2].DisplayName, "twenty newest snapshots and original timestamps retained");
        var pair = await history.SelectAsync(project, menu[0], menu[^1]);
        Check(pair.Before.Details.Contributions.SequenceEqual(symbols) && pair.After.Details.Timings.SequenceEqual(timings)
            && pair.After.BuildSeconds == 21 && pair.Before.Details.Project == manifest, "round trip all symbols and timings");
        await Measure("compare", () =>
        {
            Check(BuildHistoryService.Compare(pair.Before, pair.After).All(row => row.Difference == 0), "compare");
            return Task.CompletedTask;
        });
        var updated = Sample(22) with
        {
            Details = details with
            {
                Contributions = [new("text", "other", "a.o", 7), new("text", "other", "a.o", 12)]
            }
        };
        await store.AppendAsync(project, updated, default);
        try
        {
            await history.SelectAsync(project, menu[0], menu[^1]);
            throw new InvalidOperationException("expired ID was silently replaced");
        }
        catch (StudioXException error) when (error.Code == "BUILD_HISTORY_CHANGED")
        {
            Check(true, "expired selection rejected");
        }
        var listed = await history.ListAsync(project);
        var differences = BuildHistoryService.Compare(listed[^2], listed[^1]);
        Check(differences.Single(row => row.Category == "文件/字节" && row.Name == "a.o").Difference == 19 &&
            differences.Any(row => row.Difference < 0), "new file, removed symbols, repeated sections and signed change");
        var export = Path.Combine(output, "compare.json");
        await history.ExportAsync(listed[^2], listed[^1], export);
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(export))!;
        Check(json["before"]!["details"]!["contributions"]!.AsArray().Count == count &&
            json["comparison"]!.AsArray().Count == differences.Count, "export includes full JSON data");
        var saved = await File.ReadAllBytesAsync(path);
        using (var writer = new FileStream(path + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1, FileOptions.DeleteOnClose))
        {
            try
            {
                await store.AppendAsync(project, Sample(23), default);
                throw new InvalidOperationException("concurrent writer admitted");
            }
            catch (IOException)
            {
            }
            Check((await File.ReadAllBytesAsync(path)).SequenceEqual(saved), "parallel writer rejected without losing history");
        }
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            try
            {
                await store.AppendAsync(project, Sample(23), canceled.Token);
                throw new InvalidOperationException("canceled save succeeded");
            }
            catch (OperationCanceledException)
            {
            }
            Check((await File.ReadAllBytesAsync(path)).SequenceEqual(saved), "cancellation keeps published history intact");
        }
        var doc = System.Text.Json.Nodes.JsonNode.Parse(saved)!;
        var tables = doc["symbols"]!.AsObject();
        Check(tables.Count == 2, "distinct symbols stored separately");
        for (var i = 23; i <= 41; i++)

        {
            await store.AppendAsync(project, updated with
            {
                Id = i.ToString()
            }, default);
        }
        var trimmed = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllBytesAsync(path))!;
        Check(trimmed["symbols"]!.AsObject().Count == 1 && (await history.ListAsync(project)).Count == 20,
            "last reference removed with expired snapshot");
        tables[tables.First().Key] = Convert.ToBase64String(new byte[32]);
        await File.WriteAllTextAsync(path, doc.ToJsonString());
        var invalid = await File.ReadAllBytesAsync(path);
        try
        {
            await store.AppendAsync(project, Sample(23), default);
            throw new InvalidOperationException("corrupt history overwritten");
        }
        catch (StudioXException error) when (error.Code == "BUILD_HISTORY_FORMAT")
        {
            Check((await File.ReadAllBytesAsync(path)).SequenceEqual(invalid), "corrupt block preserved and reported");
        }
        await File.WriteAllTextAsync(path, "\r\n " + System.Text.Json.JsonSerializer.Serialize(new[] { updated }, JsonStore.Options),
            new UTF8Encoding(true));
        Check((await history.SummariesAsync(project)).Single().Id == updated.Id, "legacy array with UTF-8 signature");
        Check(BuildDetailAnalyzer.ParseMap("Linker script and memory map\n .text.f\n 0x0 0x2 a.o\n .text.f 0x1 0x3 a.o\n").Single().Bytes == 5,
            "inline and wrapped contributions combined");
        await File.WriteAllLinesAsync(Path.Combine(output, "result.txt"), results);
    }
}
