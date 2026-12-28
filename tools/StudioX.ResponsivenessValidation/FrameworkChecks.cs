using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using StudioX.Application;
using StudioX.Application.Editing;
using StudioX.Application.Output;
using StudioX.Application.Serial;
using StudioX.Application.SerialPlot;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>只在新目录生成合成数据。时间和分配用于同机比较，不把机器速度作为正确性条件。</summary>
internal static class FrameworkChecks
{
    private const int FileCount = 1200;
    private const string Relative = "sdk/include/设备/part0.h";
    private const string Source = "unsigned value = 42; /* 设备 */\n";
    private const string ToolId = "sample.tool";
    private const string Version = "1.0.0";

    internal static async Task RunAsync(string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("需要全新的隔离目录。");
        }
        var root = Path.Combine(output, ToolId, Version);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, Relative))!);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Source)));
        var hashes = new Dictionary<string, string>();
        for (var i = 0; i < FileCount; i++)
        {
            var path = $"sdk/include/设备/part{i}.h";
            File.WriteAllText(Path.Combine(root, path), Source);
            hashes.Add(path, digest);
        }
        var manifest = new ToolsetManifest(1, ToolId, Version, HostPlatform.Current, "fixture",
            new()
            {
                ["cmake"] = Relative,
                ["ninja"] = Relative
            }, hashes, Purpose: "cmake-build");
        await JsonStore.WriteAsync(Path.Combine(root, "toolset.json"), manifest);
        var catalog = new ToolsetCatalog(output);
        var files = new ProjectFileService();
        var edits = new WorkspaceEditService(files);
        var document = await files.ReadAsync(root, Relative);
        var packs = await CreatePackAsync(output, digest);
        var results = new List<Sample>();
        await MeasureAsync(results, "path-5000", () =>
        {
            var expected = Path.GetFullPath(Path.Combine(root, Relative));
            for (var i = 0; i < 5000; i++)
            {
                Require(PathBoundary.Resolve(root, Relative) == expected);
            }
            return Task.CompletedTask;
        });
        await MeasureAsync(results, "toolset-repeat-10", async () =>
        {
            for (var i = 0; i < 10; i++)
            {
                var tool = await catalog.ResolveAsync(ToolId, Version, "fixture");
                Require(tool.Manifest.Sha256.Count == FileCount);
            }
        });
        await MeasureAsync(results, "pack-index-10000", async () =>
        {
            Require((await packs.ListCatalogAsync()).Count == 1);
        });
        await MeasureAsync(results, "workspace-search-1200", async () =>
        {
            var search = await edits.SearchAsync(root, new(@"(value)\s*=\s*(\d{3})", WholeWord: true, RegularExpression: true),
                "$1 = 0", "**/*.h", "", true, [new(document, "value = 123;")]);
            Require(search.ScannedFiles == FileCount && search.Files is [{ WasOpen: true, After: "value = 0;" }]);
        });
        var bigText = string.Concat(Enumerable.Repeat("unsigned value = 42; /* text */\n", 96000));
        await MeasureAsync(results, "editor-validate-3M", () =>
        {
            EditorTextSafety.Validate(bigText);
            return Task.CompletedTask;
        });
        var sourcePath = Path.Combine(output, "main.c");
        File.WriteAllText(sourcePath, bigText);
        var large = await files.ReadAsync(output, "main.c");
        await MeasureAsync(results, "editor-save-3M", async () =>
        {
            var saved = await files.SaveAsync(output, large, bigText);
            Require(saved.DiskHash == large.DiskHash);
        });
        var chunk = string.Concat(Enumerable.Repeat("build 1234: warning 中文 sample.c:1\r\n", 128));
        await MeasureAsync(results, "log-128000", () =>
        {
            var buffer = new OutputLineBuffer();
            for (var i = 0; i < 1000; i++)
            {
                Require(buffer.Append(chunk).Count == 128);
            }
            Require(buffer.Flush() is null);
            return Task.CompletedTask;
        });
        var lines = string.Concat(Enumerable.Repeat("0123456789abcdefghijklmnopqrstuvwxyz\r\n", 16000));
        await MeasureAsync(results, "terminal-16000", () =>
        {
            var terminal = new AnsiTerminal();
            terminal.Feed(lines, DateTimeOffset.UnixEpoch, true);
            var snapshot = terminal.Snapshot(false);
            Require(snapshot.TrimmedLines == 14001 && snapshot.Text.Length == 1999 * 37 && snapshot.Spans.Count == 1999);
            return Task.CompletedTask;
        });
        var block = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("-12.5,6.75,3e2,42\r\n", 100)));
        await MeasureAsync(results, "plot-100000", () =>
        {
            var parser = new PlotStreamParser(new());
            var count = 0;
            void Accept(double[]? values, string? error)
            {
                Require(values is [-12.5, 6.75, 300, 42] && error is null);
                count++;
            }
            for (var i = 0; i < 1000; i++)
            {
                parser.Feed(block, Accept);
            }
            Require(count == 100000);
            return Task.CompletedTask;
        });
        await CheckBoundariesAsync(output, files, edits);
        await JsonStore.WriteAsync(Path.Combine(output, "measurements.json"), results);
    }

    private static async Task CheckBoundariesAsync(string output, ProjectFileService files, WorkspaceEditService edits)
    {
        var root = Directory.CreateDirectory(Path.Combine(output, "boundaries")).FullName;
        var log = new OutputLineBuffer();
        var full = new string('x', 65536);
        Require(log.Append("A\r").SequenceEqual(["A"]));
        Require(log.Append("").Count == 0);
        Require(log.Append("\nB\n\r\r\nC").SequenceEqual(["B", "", ""]));
        Require(log.Append(full + "尾\r\nEND").SequenceEqual(["C" + full[..^1], "x尾"]));
        Require(log.Flush() == "END" && log.Flush() is null);
        Require(log.Append(full + "\n").SequenceEqual([full, ""]));

        EditorTextSafety.Validate(full + "\r" + full + "\n");
        Reject("EDITOR_LINE_LENGTH", () => EditorTextSafety.Validate(full + "x"));
        Reject("EDITOR_TEXT_COMPLEXITY", () => EditorTextSafety.Validate("x" + new string('\u0301', 256)));
        Reject("EDITOR_BINARY", () => EditorTextSafety.Validate("a\0b"));
        foreach (var path in new[] { "sdk//a", "sdk/", "a/./b", "a/../b", "x/CoM² .h", "x/aux.h", "a/\u0001x" })
        {
            Reject("PATH_UNSAFE", () => PathBoundary.Resolve(root, path));
        }
        var hits = TextSearchService.Find("甲甲", new("(?=甲)", RegularExpression: true));
        Require(hits is [{ Start: 0, Length: 0 }, { Start: 1, Length: 0 }]);
        var empty = await edits.SearchAsync(root, new("x"), null, "", "", true, []);
        Require(empty.ScannedFiles == 0);

        var encodings = new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode };
        var pathOnDisk = Path.Combine(root, "文件.c");
        foreach (var encoding in encodings)
        {
            await File.WriteAllTextAsync(pathOnDisk, "旧文😀", encoding);
            var original = await files.ReadAsync(root, "文件.c");
            var saved = await files.SaveAsync(root, original, "新文😀\r\n");
            var bytes = await File.ReadAllBytesAsync(pathOnDisk);
            Require(bytes.SequenceEqual(encoding.GetPreamble().Concat(encoding.GetBytes(saved.Text))));
            Require(saved.DiskHash == Convert.ToHexString(SHA256.HashData(bytes)));
            try
            {
                await files.SaveAsync(root, original, "过期");
                throw new InvalidOperationException("过期的编辑快照被写入。");
            }
            catch (StudioXException error) when (error.Code == "EDITOR_FILE_CHANGED")
            {
                Require((await File.ReadAllBytesAsync(pathOnDisk)).SequenceEqual(bytes));
            }
        }
        Require(!Directory.EnumerateFiles(root, "*.tmp-*").Any());
        Console.WriteLine("PASS: output boundaries, Unicode limits, path aliases, empty matches, encoding and save conflicts.");
    }

    private static void Reject(string code, Action operation)
    {
        try
        {
            operation();
        }
        catch (StudioXException error) when (error.Code == code)
        {
            return;
        }
        throw new InvalidOperationException($"未按预期拒绝输入：{code}");
    }

    private static async Task<PackRepository> CreatePackAsync(string output, string digest)
    {
        var packs = new PackRepository(Path.Combine(output, "packs"));
        var directory = Path.Combine(packs.RootDirectory, "demo.pack", Version);
        var path = Path.Combine(directory, "payload", "manifest.json");
        await JsonStore.WriteAsync(path, new PackManifest(1, "demo.pack", Version, "demo", "demo",
            [new("demo", "Demo", "arm", 0, 4096, 8192, 1024, ToolId, Version, "fixture", [], [], [], [], "", [], [], [])]));
        var index = Enumerable.Range(0, 9999).ToDictionary(i => $"sdk/测量/{9999 - i}.h", _ => digest);
        index.Add("manifest.json", Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
        var canonical = string.Join('\n', index.OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => $"{item.Key}\t{item.Value.ToLowerInvariant()}"));
        var contentHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        await JsonStore.WriteAsync(Path.Combine(directory, "files.sha256.json"), index);
        await JsonStore.WriteAsync(Path.Combine(directory, "installation.json"), new
        {
            formatVersion = 1,
            contentHash
        });
        return packs;
    }

    internal static async Task MeasureAsync(List<Sample> results, string name, Func<Task> operation)
    {
        await operation();
        var samples = new List<Sample>();
        for (var i = 0; i < 3; i++)
        {
            var allocated = GC.GetTotalAllocatedBytes(true);
            var start = Stopwatch.GetTimestamp();
            await operation();
            var elapsed = Stopwatch.GetElapsedTime(start);
            samples.Add(new(name, elapsed.TotalMilliseconds, GC.GetTotalAllocatedBytes(true) - allocated));
        }
        var sample = samples.OrderBy(item => item.Milliseconds).ElementAt(1);
        results.Add(sample);
        Console.WriteLine($"{name}: {sample.Milliseconds:F2} ms, {sample.Bytes:N0} B");
    }

    private static void Require(bool condition)
    {
        if (!condition)
        {
            throw new InvalidOperationException("框架检查结果不符合预期。");
        }
    }

    internal sealed record Sample(string Name, double Milliseconds, long Bytes);
}
