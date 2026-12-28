using System.Text.Json;
using StudioX.Application.CodeIntelligence;
using StudioX.Application.Editing;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>真实 clangd 验证未打开头文件变化与翻译单元增删；只使用隔离软件夹具。</summary>
internal static class LanguageFileChangeChecks
{
    public static async Task RunAsync(string runtime, string output, Action<bool, string> check)
    {
        var project = Path.Combine(output, "project");
        Directory.CreateDirectory(Path.Combine(project, ".studiox"));
        Directory.CreateDirectory(Path.Combine(project, "device"));
        Directory.CreateDirectory(Path.Combine(project, "src"));
        const string main = "#include \"shared.hh\"\nint main(void) { return shared(1); }\n";
        const string header = "#ifdef STUDIOX_SYNC_CONFIG\n#error changed language configuration\n#endif\nstatic inline int shared(int value) { return value; }\n";
        await File.WriteAllTextAsync(Path.Combine(project, "src/main.c"), main);
        await File.WriteAllTextAsync(Path.Combine(project, "src/shared.hh"), header);
        await JsonStore.WriteAsync(Path.Combine(project, ".studiox/project.json"), new ProjectManifest(1, "file-sync-language", "offline.pack", "1.0.0",
            "offline", "offline-device", "plain", "offline.tools", "1.0.0", "gcc"));
        var device = new DeviceDefinition("offline-device", "Offline", "arm", 0x08000000, 65536, 0x20000000, 16384,
            "offline.tools", "1.0.0", "gcc", [], ["src"], ["src/main.c"], [], "linker.ld", [], [],
            [new ProjectTemplate("plain", "Plain", "Offline language fixture", "src/main.c")]);
        await JsonStore.WriteAsync(Path.Combine(project, "device/manifest.json"), new PackManifest(1, "offline.pack", "1.0.0", "Offline", "Offline", [device]));
        await using var service = new CodeIntelligenceService(runtime, Path.Combine(output, "user-data"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        async Task<CodeDiagnosticBatch> Analyze(string path, string text)
        {
            await service.SynchronizeDiagnosticsAsync(path, text, [new(path, text)], token);
            for (var i = 0; i < 120; i++)
            {
                if (service.GetDiagnostics().SingleOrDefault(batch => batch.Path == path && batch.Text == text) is { } batch)
                {
                    return batch;
                }
                await Task.Delay(25, token);
            }
            throw new InvalidOperationException("Fresh disk-dependent diagnostics missing.\n" + string.Join('\n', service.DrainLog()));
        }
        await service.StartAsync(project, token);
        check((await Analyze("src/main.c", main)).Items.All(item => item.Severity != 1), "real clangd baseline resolves a disk header without opening it");
        await File.WriteAllTextAsync(Path.Combine(project, "src/shared.hh"), "static inline int shared(int first, int second) { return first + second; }\n", token);
        await service.RefreshFilesAsync(new(project, 1, [new("src/shared.hh")]), token);
        check(service.GetDiagnostics().Count == 0, "disk change immediately withdraws the previous language snapshot");
        check((await Analyze("src/main.c", main)).Items.Any(item => item.Severity == 1), "unopened changed header reparses its open source consumer");
        await File.WriteAllTextAsync(Path.Combine(project, "src/shared.hh"), header, token);
        await service.RefreshFilesAsync(new(project, 2, [new("src/shared.hh")]), token);
        var restored = await Analyze("src/main.c", main);
        check(restored.Items.All(item => item.Severity != 1), "restored disk header clears obsolete errors");
        await CheckAutomaticIndexAsync(restored.Version);
        const string added = "int auxiliary(void) { return 42; }\n";
        await File.WriteAllTextAsync(Path.Combine(project, "src/new.c"), added, token);
        await service.RefreshFilesAsync(new(project, 3, [new("src/new.c", ProjectFileChangeKind.Created)]), token);
        check((await Analyze("src/new.c", added)).Items.All(item => item.Severity != 1), "new translation unit is included in fallback analysis discovery");
        Directory.CreateDirectory(Path.Combine(project, ".build"));
        var database = Path.Combine(project, ".build/compile_commands.json");
        async Task WriteDatabase(bool define) => await JsonStore.WriteAsync(database, new[] { new
        {
            directory = project, file = Path.Combine(project, "src/main.c"),
            arguments = new[] { "arm-none-eabi-gcc", "-std=c17", "-Isrc" }.Concat(define ? ["-DSTUDIOX_SYNC_CONFIG"] : Array.Empty<string>()).Concat(["-c", "src/main.c"]).ToArray()
        } }, token);
        await WriteDatabase(true);
        await service.RefreshFilesAsync(new(project, 4, [new(".build/compile_commands.json", ProjectFileChangeKind.Created)]), token);
        check((await Analyze("src/main.c", main)).Items.Any(item => item.Severity == 1 && item.Message.Contains("changed language configuration", StringComparison.Ordinal)),
            "new compile database changes actual source diagnostics");
        await WriteDatabase(false);
        await service.RefreshFilesAsync(new(project, 5, [new(".build/compile_commands.json")]), token);
        check((await Analyze("src/main.c", main)).Items.All(item => item.Severity != 1), "edited compile database restores clean diagnostics without editing source");
        File.Delete(Path.Combine(project, "src/shared.hh"));
        await service.RefreshFilesAsync(new(project, 6, [new("src/shared.hh", ProjectFileChangeKind.Deleted)]), token);
        check((await Analyze("src/main.c", main)).Items.Any(item => item.Severity == 1), "removed unopened header cannot retain clean consumer diagnostics");
        await JsonStore.WriteAsync(Path.Combine(output, "result.json"), new
        {
            success = true,
            hardware = false,
            log = service.DrainLog()
        }, token);

        async Task CheckAutomaticIndexAsync(int version)
        {
            // 同一会话内文档版本递增；重启 clangd 会从 1 开始。非编译单元变更仍要重新分析依赖。
            var shared = Path.Combine(project, "src/shared.hh");
            File.Delete(shared);
            await service.RefreshFilesAsync(new(project, 21, [new("src/shared.hh", ProjectFileChangeKind.Deleted)]), token);
            var missing = await Analyze("src/main.c", main);
            check(missing.Version > version && missing.Items.Any(item => item.Severity == 1),
                "fallback header deletion reports missing includes without restarting the language session");
            await File.WriteAllTextAsync(shared, header, token);
            await service.RefreshFilesAsync(new(project, 22, [new("src/shared.hh", ProjectFileChangeKind.Created)]), token);
            var repaired = await Analyze("src/main.c", main);
            check(repaired.Version > missing.Version && repaired.Items.All(item => item.Severity != 1),
                "recreating a header repairs its consumers in the same language session");
            await File.WriteAllTextAsync(Path.Combine(project, "src/report.md"), "report", token);
            var replacement = Path.Combine(project, "src/main.c.tmp");
            await File.WriteAllTextAsync(replacement, main, token);
            File.Move(replacement, Path.Combine(project, "src/main.c"), true);
            await service.RefreshFilesAsync(new(project, 23, [new("src/report.md", ProjectFileChangeKind.Created),
                new("src/main.c", ProjectFileChangeKind.Created)]), token);
            check((await Analyze("src/main.c", main)).Version > repaired.Version,
                "report creation and an atomic replacement of a known source leave the language session running");

            var cache = Directory.EnumerateFiles(Path.Combine(output, "user-data/language-cache"),
                "compile_commands.json", SearchOption.AllDirectories).Single();
            bool Indexed(string name)
            {
                using var records = JsonDocument.Parse(File.ReadAllBytes(cache));
                return records.RootElement.EnumerateArray().Any(record =>
                    Path.GetFileName(record.GetProperty("file").GetString()) == name);
            }
            var folder = Directory.CreateDirectory(Path.Combine(project, "src/moved.v1"));
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "nested.c"), "int nested;", token);
            await service.RefreshFilesAsync(new(project, 24, [new("src/moved.v1", ProjectFileChangeKind.Created)]), token);
            check(Indexed("nested.c"), "a new directory with a dotted name discovers nested translation units");
            Directory.Move(folder.FullName, Path.Combine(output, "removed.v1"));
            await service.RefreshFilesAsync(new(project, 25, [new("src/moved.v1", ProjectFileChangeKind.Deleted)]), token);
            check(!Indexed("nested.c"), "deleting a previously indexed directory removes its nested translation units");
            File.Move(Path.Combine(project, "src/report.md"), Path.Combine(project, "src/report.cpp"));
            await service.RefreshFilesAsync(new(project, 26, [new("src/report.cpp", ProjectFileChangeKind.Renamed, "src/report.md")]), token);
            check(Indexed("report.cpp"), "renaming a report to C++ adds the new translation unit");
            File.Move(Path.Combine(project, "src/report.cpp"), Path.Combine(project, "src/report.md"));
            await service.RefreshFilesAsync(new(project, 27, [new("src/report.md", ProjectFileChangeKind.Renamed, "src/report.cpp")]), token);
            check(!Indexed("report.cpp"), "renaming a translation unit to a report drops the old entry");
            await File.WriteAllTextAsync(Path.Combine(project, "src/missed.c"), "int missed;", token);
            await service.RefreshFilesAsync(new(project, 28, [], RequiresRescan: true), token);
            check(Indexed("missed.c"), "watcher overflow still discovers translation units without individual notifications");
        }
    }
}
