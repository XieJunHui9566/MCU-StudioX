using System.Security.Cryptography;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

internal static class EspressifReuseChecks
{
    internal static async Task RunAsync(string folder)
    {
        const string cmake = """
            cmake_minimum_required(VERSION 3.16)
            set(IDF_TARGET "esp32s3" CACHE STRING "StudioX locked SDK target")
            set(EXTRA_COMPONENT_DIRS "${CMAKE_CURRENT_LIST_DIR}/src")
            set(COMPONENTS src)
            include($ENV{IDF_PATH}/tools/cmake/project.cmake)
            project(Fixture)
            """;
        const string component = """
            idf_component_register(SRCS "main.c" INCLUDE_DIRS "." "../include" EMBED_TXTFILES "web/index.html")
            """;
        Check(EspressifReuseInputs.Declarative(cmake) && EspressifReuseInputs.Declarative(component, true),
            "StudioX IDF template and local embedded files are eligible");
        foreach (var command in new[] { "add_custom_target(probe ALL COMMAND probe)", "add_custom_command(OUTPUT out COMMAND gen)",
            "execute_process(COMMAND probe)", "file(READ external value)", "include(user.cmake)", "if(EXISTS file)",
            "set(mode $ENV{MODE})", "cmake_language(EVAL CODE value)", "idf_component_register(SRCS ../outside.c)" })

        {
            Check(!EspressifReuseInputs.Declarative(cmake + "\n" + command), "dynamic CMake rejected: " + command);
        }

        var original = Directory.CreateDirectory(Path.Combine(folder, "original")).FullName;
        var stage = Directory.CreateDirectory(Path.Combine(folder, "stage")).FullName;
        var toolsRoot = Directory.CreateDirectory(Path.Combine(folder, "tools")).FullName;
        await File.WriteAllTextAsync(Path.Combine(toolsRoot, "python.exe"), "fixture");
        var project = new ProjectManifest(1, "Fixture", "local", "1.0.0", new string('A', 64), "ESP32-S3", "hello",
            "espressif.idf", "5.5.4", "esp-idf", Espressif: new("esp-idf", "esp32s3", "5.5.4"));
        var tools = new ResolvedToolset(new(1, "espressif.idf", "5.5.4", "win-x64", "esp-idf",
            new()
            {
                ["python"] = "python.exe"
            }, new()), toolsRoot, "tools");
        foreach (var directory in new[] { original, stage })
        {
            await JsonStore.WriteAsync(Path.Combine(directory, ".studiox/project.json"), project);
            await File.WriteAllTextAsync(Path.Combine(directory, "CMakeLists.txt"), cmake);
            Directory.CreateDirectory(Path.Combine(directory, "src/web"));
            await File.WriteAllTextAsync(Path.Combine(directory, "src/CMakeLists.txt"), component);
            foreach (var relative in new[] { "src/main.c", "src/web/index.html", "sdkconfig", ".build/build.ninja",
                ".build/CMakeCache.txt", ".build/CMakeFiles/rules.ninja", ".build/studiox-idf-runtime.json",
                ".build/app.bin", ".build/app.elf", ".build/compile_commands.json", ".build/project_description.json",
                ".build/flasher_args.json", ".build/bootloader/bootloader.bin" })
            {
                var path = PathBoundary.Resolve(directory, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, "{}");
            }
        }
        var api = Directory.CreateDirectory(Path.Combine(stage, ".build/.cmake/api/v1/reply")).FullName;
        await File.WriteAllTextAsync(Path.Combine(api, "index-fixture.json"),
            """{"reply":{"client-studiox":{"cmakeFiles-v1":{"jsonFile":"inputs.json"}}}}""");
        var inputs = Path.Combine(api, "inputs.json");
        await JsonStore.WriteAsync(inputs, new
        {
            inputs = new[] { new { path = Path.Combine(folder, "external.cmake") } }
        });
        Check(!await EspressifReuseInputs.EligibleAsync(stage, toolsRoot, default), "external configure input rejected");
        await JsonStore.WriteAsync(inputs, new
        {
            inputs = new[] { new { path = "CMakeLists.txt" } }
        });
        var hash = Convert.ToHexString(SHA256.HashData("{}"u8));
        const string bin = ".build/app.bin";
        var receipt = new BuildReceipt(project, tools.Fingerprint, [new(bin, "bin", hash, ".build/app.elf", hash)],
            await DebugSourceStamp.ComputeAsync(original, default),
            new(".build/flasher_args.json", hash, "esp32s3", "dio", "80m", "4MB", true, [new(0, bin, hash, 2)]));
        var pathToReceipt = PathBoundary.Resolve(original, BuildReceipt.RelativePath);
        var gitData = Path.Combine(Directory.CreateDirectory(Path.Combine(original, ".git")).FullName, "index");
        using var gitLock = new FileStream(gitData, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        Check(EspressifBuildReuse.ImagesMatch(original, receipt, default), "published image and symbols match receipt");
        var candidate = await EspressifBuildReuse.CaptureAsync(original, stage, tools, new(), receipt,
            [Path.Combine(original, bin)], default) ?? throw new InvalidOperationException("Cannot cache valid fixture");
        await JsonStore.WriteAsync(pathToReceipt, receipt);
        candidate.Remember(original);
        Check(EspressifBuildReuse.Take(original, pathToReceipt, false) == candidate, "published receipt accepted once");
        File.Delete(pathToReceipt);
        Check(await HitAsync() && File.Exists(pathToReceipt), "unchanged build reissues validated receipt");
        Check(EspressifBuildReuse.Take(original, pathToReceipt, false) == candidate, "repeated build remains eligible");
        File.Delete(pathToReceipt);
        Check(!await HitAsync(tools with
        {
            Fingerprint = "other"
        }), "different SDK fingerprint rejected");
        foreach (var relative in new[] { "src/main.c", "src/web/index.html", "sdkconfig", ".build/build.ninja",
            ".build/CMakeCache.txt", ".build/app.bin", ".build/app.elf", ".build/bootloader/bootloader.bin" })
        {
            var file = PathBoundary.Resolve(original, relative);
            var time = File.GetLastWriteTimeUtc(file);
            await File.WriteAllTextAsync(file, "[]");
            File.SetLastWriteTimeUtc(file, time);
            Check(!await HitAsync(), "same-size, same-time edit rejected for " + relative);
            if (relative is ".build/app.bin" or ".build/app.elf")

            {
                Check(!EspressifBuildReuse.ImagesMatch(original, receipt, default), "altered image or symbols rejected before publication");
            }
            await File.WriteAllTextAsync(file, "{}");
            File.SetLastWriteTimeUtc(file, time);
        }
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();
        try
        {
            await HitAsync(token: aborted.Token);
            throw new InvalidOperationException("Cancellation ignored");
        }
        catch (OperationCanceledException)
        {
        }
        Check(!File.Exists(pathToReceipt), "cancellation leaves no receipt");
        candidate.Remember(original);
        Check(EspressifBuildReuse.Take(original, pathToReceipt, false) is null, "missing receipt after cleanup invalidates cache");
        await JsonStore.WriteAsync(pathToReceipt, receipt with
        {
            ToolFingerprint = "stale"
        });
        candidate.Remember(original);
        Check(EspressifBuildReuse.Take(original, pathToReceipt, false) is null, "modified receipt invalidates cache");
        File.Delete(pathToReceipt);
        await File.AppendAllTextAsync(Path.Combine(stage, ".build/build.ninja"), "modified");
        Check(!await HitAsync() && !File.Exists(Path.Combine(stage, ".build/studiox-idf-runtime.json")),
            "private graph edits invalidate native cache");

        async Task<bool> HitAsync(ResolvedToolset? selected = null, CancellationToken token = default) =>
            await candidate.TryReuseAsync(original, stage, project, selected ?? tools, new(), null, null, token) is { Success: true };

        static void Check(bool result, string description)
        {
            if (!result)
            {
                throw new InvalidOperationException(description);
            }
            Console.WriteLine("PASS " + description);
        }
    }
}
