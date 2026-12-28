using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using StudioX.Application;
using StudioX.Application.BuildConfiguration;
using StudioX.Application.CodeIntelligence;
using StudioX.Application.Editing;
using StudioX.Application.Output;
using StudioX.Engine;
using StudioX.Foundation;
using static FrameworkChecks;

internal static class BatchChecks
{
    internal static async Task RunAsync(string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("需要全新的隔离目录。");
        }
        Directory.CreateDirectory(output);
        var results = new List<Sample>();
        await QuickOpenAsync(results);
        await NavigationAsync(output, results);
        await RegistrationAsync(output, results);
        await DiagnosticsAsync(output, results);
        await MemoryAsync(output, results);
        await CheckBoundariesAsync(output);
        await JsonStore.WriteAsync(Path.Combine(output, "measurements.json"), results);
    }

    private static async Task QuickOpenAsync(List<Sample> results)
    {
        // 只测已有索引上的逐键筛选。排序基准保留原来的三个键和相同键的输入次序。
        var paths = Enumerable.Range(0, 60000).Select(i => i * 7919 % 60000).Select(i =>
            $"modules/{i % 7}/part{i / 100}/{(i % 3 == 0 ? "test_" : "")}source{i}.c").ToArray();
        string[] queries = ["", "s", "sou", "source5", "part31/", "source404404"];
        var expected = queries.Select(query => paths.Where(p => p.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => !Path.GetFileName(p).StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .ThenBy(p => p.Length).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).Take(300).ToArray()).ToArray();
        var index = (WorkspaceFileIndex)Activator.CreateInstance(typeof(WorkspaceFileIndex),
            BindingFlags.NonPublic | BindingFlags.Instance, null, [paths], null)!;
        await MeasureAsync(results, "quick-open-60000", async () =>
        {
            for (var i = 0; i < queries.Length; i++)
            {
                Require((await index.SearchAsync(queries[i])).SequenceEqual(expected[i]));
            }
        });
    }

    private static async Task NavigationAsync(string output, List<Sample> results)
    {
        var root = Directory.CreateDirectory(Path.Combine(output, "python")).FullName;
        var text = "def sample():\n    pass\n" + string.Concat(Enumerable.Repeat("sample()\nother.value()\n", 4000))
            + "unresolved" + string.Concat(Enumerable.Repeat(".member", 500)) + "\n";
        var service = new PythonNavigationService();
        await MeasureAsync(results, "python-references-4001", async () =>
        {
            var locations = await service.FindAsync(root, "main.py", text, 5, true);
            Require(locations.Count == 4001 && locations[^1].Range.Start.Line == 8000);
        });
    }

    private static async Task RegistrationAsync(string output, List<Sample> results)
    {
        var root = Directory.CreateDirectory(Path.Combine(output, "cmake")).FullName;
        var files = Enumerable.Range(0, 1000).Select(i => $"module_{i:D4}.c").ToArray();
        var entries = files.Select(file => "    " + file + " # " + new string('x', 48) + "\r\n").ToArray();
        var text = "add_executable(app\r\n" + string.Concat(entries) + ")\r\n";
        var expected = text;
        var operations = new List<SourceRegistrationOperation>();
        for (var i = 0; i < files.Length; i += 2)
        {
            expected = expected.Replace(files[i], "", StringComparison.Ordinal);
            operations.Add(new(SourceRegistrationKind.Remove, files[i]));
        }
        var source = new SourceDocument("CMakeLists.txt", text, Encoding.UTF8, "", false);
        var context = new SourceRegistrationContext(root, "", new(source, text), true, false, [new("app", files)]);
        var service = new SourceRegistrationService(new ProjectFileService());
        await MeasureAsync(results, "cmake-remove-500", () =>
        {
            Require(service.Prepare(context, "app", operations).Change.After == expected);
            return Task.CompletedTask;
        });
    }

    private static async Task DiagnosticsAsync(string output, List<Sample> results)
    {
        var project = Directory.CreateDirectory(Path.Combine(output, "build-log")).FullName;
        await File.WriteAllTextAsync(Path.Combine(project, "main.c"), "");
        var progress = Enumerable.Range(1, 20000).Select(i => $"[{i}/20000] Building C object file_{i}.c").ToArray();
        await MeasureAsync(results, "progress-20000", () =>
        {
            var count = 0;
            foreach (var line in progress)
            {
                Require(BuildOutputParser.Tone(line) == OutputTone.Information && BuildOutputParser.Stage(line) is null &&
                    BuildOutputParser.Measure(line)?.Completed == ++count);
            }
            return Task.CompletedTask;
        });
        var log = string.Join("\r\n", progress) + "\r\n" + string.Concat(Enumerable.Range(0, 3000)
            .Select(i => $"main.c:{i % 300 + 1}:7: \u001b[33mwarning:\u001b[0m unused value\r\n"));
        await MeasureAsync(results, "diagnostics-23000", () =>
        {
            var diagnostics = BuildDiagnostics.Parse(project, log);
            Require(diagnostics.Count == 300 && diagnostics[^1] == new BuildDiagnostic("main.c", 300, 7, true, "unused value"));
            return Task.CompletedTask;
        });
    }

    private static async Task MemoryAsync(string output, List<Sample> results)
    {
        var elf = Path.Combine(output, "app.elf");
        var map = Path.Combine(output, "app.map");
        await File.WriteAllTextAsync(map, "Memory Configuration\nFLASH 0x08000000 0x10000 xr\nLinker script and memory map\n");
        var data = new byte[84];
        "\u007fELF"u8.CopyTo(data);
        data[4] = data[5] = 1;
        data[16] = 2;
        data[28] = 52;
        data[42] = 32;
        data[44] = data[52] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(60), 0x08000000);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64), 0x08000000);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(68), 4096);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(72), 4096);
        await using (var file = File.Create(elf))
        {
            await file.WriteAsync(data);
            file.SetLength(32 * 1024 * 1024);
        }
        await MeasureAsync(results, "elf-32MiB", async () =>
        {
            Require(await BuildMemoryAnalyzer.AnalyzeAsync(elf, map) is [{ Name: "FLASH", Used: 4096 }]);
        });
    }

    private static async Task CheckBoundariesAsync(string output)
    {
        var ties = Enumerable.Range(0, 400).Select(i => $"dir/{i:D3}.c").Prepend("X.c").Prepend("x.C").ToArray();
        var index = (WorkspaceFileIndex)Activator.CreateInstance(typeof(WorkspaceFileIndex),
            BindingFlags.NonPublic | BindingFlags.Instance, null, [ties], null)!;
        Require((await index.SearchAsync("x")).SequenceEqual(["x.C", "X.c"]));
        Require((await index.SearchAsync("")) is ["x.C", "X.c", .., "dir/297.c"]);

        Require(WorkspaceEditService.ApplyText("abc", [new(2, 1, ""), new(0, 0, "一"), new(0, 0, "二")]) == "一二ab");
        Reject(() => WorkspaceEditService.ApplyText("abc", [new(0, 2, ""), new(1, 1, "x")]), "WORKSPACE_EDIT_RANGE");
        Reject(() => WorkspaceEditService.ApplyText("x", [new(0, 0, new string('z', 4 * 1024 * 1024))]), "WORKSPACE_SEARCH_LIMIT");

        var root = Directory.CreateDirectory(Path.Combine(output, "diagnostic-boundaries")).FullName;
        Directory.CreateDirectory(Path.Combine(root, ".build"));
        await File.WriteAllTextAsync(Path.Combine(root, "same.c"), "");
        await File.WriteAllTextAsync(Path.Combine(root, ".build", "same.c"), "");
        await File.WriteAllTextAsync(Path.Combine(output, "outside.c"), "");
        const string log = "same.c:2:3: warning: item\r\nCMake Error at same.c:4 (bad_command):\r\n  detail\r  中文\n\n" +
            "../same.c:5: fatal error: final\nsame.c:2:3: warning: item\n../../outside.c:6: error: hidden\n";
        Require(BuildDiagnostics.Parse(root, log) is
            [{ RelativePath: ".build/same.c", Line: 2, Column: 3, IsWarning: true },
            { RelativePath: "same.c", Line: 4, Message: "detail\n中文" },
            { RelativePath: "same.c", Line: 5, IsWarning: false }]);
        try
        {
            BuildDiagnostics.Parse(root, log, new CancellationToken(true));
            throw new InvalidOperationException("诊断解析忽略取消。");
        }
        catch (OperationCanceledException)
        {
        }
        const string mx = "[MX251] 编译源文件 [1/2] src/main.c";
        Require(BuildOutputParser.Stage(mx) == "MX251 · 编译源文件" && BuildOutputParser.Measure(mx)?.Percent == 50);
        Require(BuildOutputParser.Measure("[MX251] 链接固件") is null);
        Require(BuildOutputParser.Measure("校验开发环境组件 sdk 50%（1,000/2,000）") == new OutputMeasurement(1000, 2000));
        Require(BuildOutputParser.Measure("[025%] 正在处理") == new OutputMeasurement(25, 100, true));
        foreach (var invalid in new[] { "[12:00:00]", "[1/0]", "[2/1]", "[-1/3]", "[1,2/3]", "[101%]", "[1/2]x", "[1\0/2]", "[1/18446744073709551616]" })
        {
            Require(BuildOutputParser.Measure(invalid) is null);
        }
        Require(BuildOutputParser.Tone("[12:24:59] [成功] done") == OutputTone.Success);
        Require(BuildOutputParser.Tone("[2/3] warning: value") == OutputTone.Warning);
        Require(BuildOutputParser.Tone("[2/3] undefined reference to foo") == OutputTone.Error);
        Require(BuildOutputParser.Tone("CMake Error at path") == OutputTone.Error);
        Console.WriteLine("PASS stable ties, edit limits, diagnostic paths, cancellation and progress boundaries");
    }

    private static void Reject(Action action, string code)
    {
        try
        {
            action();
        }
        catch (StudioXException error) when (error.Code == code)
        {
            return;
        }
        throw new InvalidOperationException($"修改计划应被拒绝并报告 {code}。");
    }

    private static void Require(bool condition)
    {
        if (!condition)
        {
            throw new InvalidOperationException("批量处理结果与预期不一致。");
        }
    }
}
