using System.Security.Cryptography;
using System.Text.Json;
using StudioX.Application.Health;
using StudioX.Engine;
using StudioX.Foundation;

internal static class VendorBuildChecks
{
    // 接收厂商生成的独立工程目录，所有编辑仅在新的隔离副本中进行。无需驱动或实板。
    public static async Task<int> RunAsync(string runtime, string output, string[] examples)
    {
        output = Path.GetFullPath(output);
        if (Directory.Exists(output))
        {
            throw new InvalidOperationException("Select a new output directory");
        }
        var data = Path.Combine(output, "data");
        Directory.CreateDirectory(data);
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var builds = new BuildService(catalog, userDataDirectory: data);
        var inspect = new ProjectDirectoryInspector(new CubeMxImportService(catalog));
        var testedGuards = false;
        for (var index = 0; index < examples.Length; index++)
        {
            var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(examples[index]));
            if (output.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))

            {
                throw new InvalidOperationException("Output must be outside the source directory");
            }
            var root = Path.Combine(output, "中文 工程 " + index);
            await ProjectSourceSnapshot.CopyAsync(source, root, default);
            var original = await ProjectSourceSnapshot.HashAsync(root, false, default);
            var vendor = (await inspect.InspectAsync(root)).Vendor ?? throw new InvalidOperationException(source);
            var preview = await VendorProjectService.PreviewAsync(root, vendor);
            Check(!File.Exists(Path.Combine(root, ".studiox/project.json")), "preview mutated project");
            var project = await VendorProjectService.ImportAsync(root, preview);
            Check(project == (await inspect.InspectAsync(root)).Existing && project.Kind == ProjectKind.Vendor, "reopen");
            var standalone = vendor.BuildFiles.Any(path => path.EndsWith(".uvprojx", StringComparison.OrdinalIgnoreCase));
            Check(project.Vendor?.StandaloneCMake == standalone, "Unexpected vendor conversion mode");
            var cmake = Path.Combine(root, "CMakeLists.txt");
            var script = standalone ? await File.ReadAllBytesAsync(cmake) : null;
            var health = new ProjectHealthService(catalog, builds);
            var report = await health.InspectAsync(root);
            Check(report.CanBuild, report.ToText());
            var configure = await builds.ConfigureAsync(root);
            Check(configure.Success, configure.Log);
            using var database = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, ".build/compile_commands.json")));
            Check(database.RootElement.EnumerateArray().Any(item => Path.GetFullPath(item.GetProperty("file").GetString()!) ==
                Path.GetFullPath(Path.Combine(root, project.EntryFile!))), "unmapped entry in compilation database");
            var result = await builds.BuildAsync(root);
            Check(result.Success, result.Log);
            await builds.RequireCurrentArtifactsAsync(root, project, result);
            Check(standalone
                ? LegacyMdkChecks.OriginalInputs(root) == original && (await File.ReadAllBytesAsync(cmake)).SequenceEqual(script!)
                : await ProjectSourceSnapshot.HashAsync(root, false, default) == original, "vendor input changed");
            var image = await File.ReadAllBytesAsync(Path.Combine(root, ".build/firmware.bin"));
            var artifacts = result.Artifacts.Select(Path.GetExtension).ToHashSet();
            Check(artifacts.IsSupersetOf([".bin", ".hex", ".elf", ".map"]), "artifacts");
            var after = await health.InspectAsync(root);
            Check(after.CanBuild, after.ToText());
            Console.WriteLine($"PASS {project.DeviceId} {project.Vendor!.ConfigurationFile} {image.Length} B {Convert.ToHexString(SHA256.HashData(image))}, {after.Summary}");

            var descriptor = Path.Combine(root, vendor.ConfigurationFile);
            var bytes = await File.ReadAllBytesAsync(descriptor);
            await File.AppendAllTextAsync(descriptor, "\n");
            await RejectAsync("BUILD_HISTORY_STALE", () => BuildDetailsService.RequireCurrentInputsAsync(root));
            await File.WriteAllBytesAsync(descriptor, bytes);
            if (standalone)
            {
                var mdk = PathBoundary.Resolve(root, vendor.BuildFiles.Single(path => path.EndsWith(".uvprojx", StringComparison.OrdinalIgnoreCase)));
                File.Move(mdk, mdk + ".old");
                await builds.RequireCurrentArtifactsAsync(root, project, result);
                File.Move(descriptor, descriptor + ".missing");
                var detached = await builds.BuildAsync(root);
                Check(detached.Success, detached.Log);
                await builds.RequireCurrentArtifactsAsync(root, project, detached);
                Check((await inspect.InspectAsync(root, review: true)).Existing == project &&
                    (await File.ReadAllBytesAsync(cmake)).SequenceEqual(script!), "Missing vendor project changed the CMake target");
                Console.WriteLine("PASS standalone build without vendor configuration or MDK files");
            }
            if (testedGuards)
            {
                continue;
            }
            testedGuards = true;
            await BuildDetailsService.RequireCurrentInputsAsync(root);
            var entry = Path.Combine(root, project.EntryFile!);
            var code = await File.ReadAllBytesAsync(entry);
            await File.AppendAllTextAsync(entry, "\n#error STUDIOX_VENDOR_NEGATIVE\n");
            var failed = await builds.BuildAsync(root);
            Check(!failed.Success && failed.Log.Contains("STUDIOX_VENDOR_NEGATIVE") &&
                !File.Exists(Path.Combine(root, BuildReceipt.RelativePath)), "stale receipt after compilation error");
            await File.WriteAllBytesAsync(entry, code);
            await builds.SaveSettingsAsync(root, new(Optimization: CompilerOptimization.Os, DebugInfo: CompilerDebugInfo.Standard));
            var optimized = await builds.BuildAsync(root);
            Check(optimized.Success, optimized.Log);
            await builds.RequireCurrentArtifactsAsync(root, project, optimized);
            var required = standalone ? cmake : descriptor;
            File.Move(required, required + ".missing");
            await RejectAsync(standalone ? "MDK_OUTPUT" : "PROJECT_UNKNOWN", () => VendorProjectService.CheckAsync(root, project, default));
            Check((await inspect.InspectAsync(root)).Existing == project, "repair after export interrupted");
            File.Move(required + ".missing", required);
            Console.WriteLine("PASS changed metadata, failed build invalidation, recovery with -Os -g2, repairable missing marker");
        }
        return 0;

        static async Task RejectAsync(string code, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (StudioXException ex) when (ex.Code == code)
            {
                return;
            }
            throw new InvalidOperationException("Expected failure " + code);
        }
        static void Check(bool condition, string error)
        {
            if (!condition)
            {
                throw new InvalidOperationException(error);
            }
        }
    }
}
