using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using StudioX.Engine;
using StudioX.Engine.Arduino;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>用独立参考实现检查快照、归档长度与失败后的仓库状态，不加载插件或访问硬件。</summary>
internal static class StorageBoundaryChecks
{
    internal static async Task RunAsync(string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("需要全新的隔离目录。");
        }
        var root = Directory.CreateDirectory(Path.Combine(output, "中文工程")).FullName;
        await SourcesAsync(root);
        await ArchivesAsync(output);
        Console.WriteLine("PASS storage boundaries");
    }

    private static async Task SourcesAsync(string root)
    {
        var pair = Method<Func<string, CancellationToken, Task<(string Project, string Inputs)>>>("ProjectSourceSnapshot", "HashPairAsync");
        var zephyr = Method<Func<string, CancellationToken, Task<string>>>("Zephyr.ZephyrSourceSnapshot", "HashAsync");
        var debug = Method<Func<string, CancellationToken, Task<string>>>("Debugging.DebugSourceStamp", "ComputeAsync");
        string Add(string relative, string content)
        {
            var path = Path.GetFullPath(Path.Combine(root, relative));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }
        var manifest = new ProjectManifest(1, "中文工程", "fixture.pack", "1.0.0", new string('0', 64),
            "fixture", "minimal", "fixture.tools", "1.0.0", "fixture-compiler");
        var project = Add(".studiox/project.json", "\ufeff" + JsonSerializer.Serialize(manifest, JsonStore.Options));
        Require(await ProjectService.ReadForInspectionAsync(root, default) == manifest);
        var a = Add("src/甲.C", "int a;");
        var b = Add("src/empty.h", "");
        var c = Add("src/.build/config", "nested");
        var d = Add("build/test.c", "ignored by Zephyr");
        var e = Add("src0.h", new string('z', 135000));
        Add(".git/test.c", "ignored");
        Add(".build/test.c", "ignored");
        Add(".studiox/draft.h", "ignored");
        string Expected(params string[] files) => StorageChecks.Reference(root,
            files.OrderBy(file => Path.GetRelativePath(root, file).Replace('\\', '/'), StringComparer.Ordinal));
        var first = await pair(root, default);
        Require(first.Project == Expected(project, a, b, c, d, e));
        Require(first.Inputs == Expected(a, b, c, d, e));
        Require(await ArduinoSourceSnapshot.HashAsync(root, false, default) == first.Inputs);
        Require(await zephyr(root, default) == Expected(a, b, c, e));
        var stamp = await debug(root, default);
        Require(stamp == StorageChecks.Reference(root, new[] { a, b, e }.Order(StringComparer.OrdinalIgnoreCase)));
        var time = File.GetLastWriteTimeUtc(a);
        File.WriteAllText(a, "int b;");
        File.SetLastWriteTimeUtc(a, time);
        var second = await pair(root, default);
        Require(first.Project != second.Project && first.Inputs != second.Inputs && stamp != await debug(root, default));
        File.AppendAllText(project, " ");
        var third = await pair(root, default);
        Require(second.Project != third.Project && second.Inputs == third.Inputs);
        await RejectAsync<OperationCanceledException>(() => pair(root, new CancellationToken(true)));
        Require((await BoundedFile.ReadAllBytesAsync(b, 0, "LIMIT", default)).Length == 0);
        Require((await BoundedFile.ReadAllBytesAsync(a, 6, "LIMIT", default)).Length == 6);
        await RejectAsync<StudioXException>(() => BoundedFile.ReadAllBytesAsync(a, 5, "LIMIT", default), "LIMIT");
        File.WriteAllText(project, new string(' ', 1024 * 1024 + 1));
        await RejectAsync<StudioXException>(() => ProjectService.ReadForInspectionAsync(root, default), "HEALTH_FILE_SIZE");
    }

    private static async Task ArchivesAsync(string output)
    {
        var transfer = new ArchiveTransfer();
        using var input = new MemoryStream(new byte[65537]);
        using var target = new MemoryStream();
        await RejectAsync<StudioXException>(() => transfer.CopyAsync(input, target, 65536, "LIMIT", default, null).AsTask(), "LIMIT");
        Require(target.Length == 65536);

        var root = Directory.CreateDirectory(Path.Combine(output, "zephyr")).FullName;
        var templates = Directory.CreateDirectory(Path.Combine(root, "templates")).FullName;
        var files = new Dictionary<string, string>
        {
            ["CMakeLists.txt"] = "templates/CMakeLists.txt",
            ["prj.conf"] = "templates/prj.conf",
            ["src/main.c"] = "templates/main.c"
        };
        File.WriteAllText(Path.Combine(templates, "CMakeLists.txt"), "project(test)");
        File.WriteAllText(Path.Combine(templates, "prj.conf"), "");
        File.WriteAllText(Path.Combine(templates, "main.c"), new string(' ', 131077));
        var manifest = new ZephyrPackManifest(ZephyrPackValidator.SchemaId, 1, "fixture.zephyr", "1.0.0", "Fixture", "Vendor",
            "4.2.0", true, [new ZephyrBoardDefinition("fixture", "Fixture", "chip", "target", "rev1",
                [new ZephyrProjectTemplate("app", "App", "Offline", files)])]);
        await JsonStore.WriteAsync(Path.Combine(root, ZephyrPackValidator.ManifestFile), manifest);
        var archive = Path.Combine(output, "zephyr.mcupack");
        await ZephyrPackArchiveWriter.WriteAsync(root, archive);
        var repository = new ZephyrPackRepository(Path.Combine(output, "zephyr-installed"));
        var installed = await repository.ImportAsync(archive);
        Require((await ZephyrPackRepository.VerifyAsync(installed)).ContentHash == installed.ContentHash);
        using (var update = ZipFile.Open(archive, ZipArchiveMode.Update))
        {
            using var entry = update.GetEntry("templates/main.c")!.Open();
            entry.WriteByte(42);
        }
        await RejectAsync<StudioXException>(() => repository.ImportAsync(archive), "ZEPHYR_PACK_HASH");
        Require(!Directory.EnumerateDirectories(repository.RootDirectory, ".import-*").Any());
        Require((await repository.ListAsync()).Single().ContentHash == installed.ContentHash);

        var broken = Path.Combine(output, "broken.mcupack");
        var invalid = new PackRepository(Path.Combine(output, "ordinary"));
        using (var zip = ZipFile.Open(broken, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
            {
                writer.Write("{}");
            }
            using var index = new StreamWriter(zip.CreateEntry("files.sha256.json").Open());
            index.Write("{\"manifest.json\":\"a\",\"manifest.json\":\"b\"}");
        }
        await RejectAsync<JsonException>(() => invalid.ImportAsync(broken));
        Require(!Directory.EnumerateFileSystemEntries(invalid.RootDirectory).Any());
    }

    private static T Method<T>(string type, string name) where T : Delegate
        => typeof(ProjectService).Assembly.GetType("StudioX.Engine." + type, true)!
            .GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<T>();

    private static async Task RejectAsync<T>(Func<Task> action, string? code = null) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T error) when (code is null || error is StudioXException failure && failure.Code == code)
        {
            return;
        }
        throw new InvalidOperationException("未拒绝异常输入 " + (code ?? typeof(T).Name));
    }

    private static void Require(bool value, [CallerArgumentExpression(nameof(value))] string? check = null)
    {
        if (!value)
        {
            throw new InvalidOperationException(check);
        }
    }
}
