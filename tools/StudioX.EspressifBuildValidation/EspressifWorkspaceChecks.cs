using System.Text.Json;
using StudioX.Engine;
using StudioX.Foundation;

internal static class EspressifWorkspaceChecks
{
    internal static async Task<int> RunAsync(string runtime, string projects, string output)
    {
        if (!OperatingSystem.IsWindows())

        {
            throw new PlatformNotSupportedException("The private IDF workspace is used on Windows.");
        }
        var source = PathBoundary.Resolve(projects, "esp32c3_freertos");
        if (Inside(source, output) || Inside(runtime, output) ||
            Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())

        {
            throw new ArgumentException("Use a new empty output directory outside the input project and runtime.");
        }

        var root = Path.Combine(output, "中文 工程");
        var data = Path.Combine(output, "data");
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var builds = new BuildService(catalog, userDataDirectory: data);
        CopyInputs(source, root);
        var project = await ProjectService.ReadAsync(root);
        if (project.Espressif is not { Framework: "esp-idf", Target: "esp32c3" } || project.TemplateId != "freertos")

        {
            throw new ArgumentException("Expected the ESP32-C3 FreeRTOS template.");
        }

        var entry = (project.EntryFile ?? "src/main.c").Replace('\\', '/');
        var sourceFile = PathBoundary.Resolve(root, entry);
        var component = Path.GetDirectoryName(entry)!.Replace('\\', '/');
        var cmake = PathBoundary.Resolve(root, component + "/CMakeLists.txt");
        var original = await File.ReadAllTextAsync(cmake);
        Check(original.Contains("INCLUDE_DIRS", StringComparison.Ordinal), "Missing template INCLUDE_DIRS");
        var empty = component + "/empty_include";
        Directory.CreateDirectory(PathBoundary.Resolve(root, empty));
        await File.WriteAllTextAsync(cmake, original.Replace("INCLUDE_DIRS", "INCLUDE_DIRS \"empty_include\"", StringComparison.Ordinal));

        var stage = EspressifWorkspacePath.Project(data, root);
        var receipt = PathBoundary.Resolve(root, ".build/studiox-build-receipt.json");
        var marker = PathBoundary.Resolve(stage, ".build/studiox-idf-runtime.json");
        var results = new List<object>();
        Check(!Directory.Exists(Path.Combine(root, ".build")) && !Directory.Exists(stage), "First build must start without caches");
        await ExpectSuccessAsync("fresh");

        // 只清理本次测试私有 data 下的镜像，保留工程端的产物和旧清单，模拟缓存被系统回收。
        var owned = PathBoundary.Resolve(data, Path.GetRelativePath(data, stage).Replace('\\', '/'));
        Directory.Delete(owned, recursive: true);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(owned)!, "inputs.json"), """["removed/obsolete.c"]""");
        await ExpectSuccessAsync("lost-workspace");

        // 私有记录写到一半，另有未登记的陈旧输入。重新配置必须能继续到真实的 C 编译错误。
        var stale = PathBoundary.Resolve(stage, component + "/obsolete.c");
        await File.WriteAllTextAsync(stale, "#error STUDIOX_STALE_INPUT\n");
        await File.WriteAllTextAsync(marker, "{\"projectDirectory\":");
        var bytes = await File.ReadAllBytesAsync(sourceFile);
        const string diagnostic = "STUDIOX_WORKSPACE_INTENTIONAL_ERROR";
        try
        {
            await File.AppendAllTextAsync(sourceFile, $"\n#error {diagnostic}\n");
            var failed = await BuildAsync("broken-source");
            Check(!failed.Success && !failed.TimedOut && failed.Log.Contains(diagnostic, StringComparison.Ordinal),
                "Expected the original C compiler diagnostic after recovering the damaged cache");
            Check(!File.Exists(receipt) && failed.Artifacts.Count == 0, "Failed build retained a download receipt or artifacts");
            Check(!File.Exists(stale), "Stale private input survived synchronization");
            using var restored = JsonDocument.Parse(await File.ReadAllBytesAsync(marker));
            Check(SamePath(restored.RootElement.GetProperty("projectDirectory").GetString()!, stage), "Private runtime record not rebuilt");
        }
        finally
        {
            await File.WriteAllBytesAsync(sourceFile, bytes);
        }
        await ExpectSuccessAsync("repaired");
        await JsonStore.WriteAsync(Path.Combine(output, "result.json"), new
        {
            results,
            hardware = false
        });
        Console.WriteLine("PASS ESP32-C3 IDF private workspace, recovery and receipt invalidation");
        return 0;

        async Task<BuildReport> BuildAsync(string step)
        {
            Console.WriteLine("BUILD " + step);
            var report = await builds.BuildAsync(root, new ProgressText());
            await File.WriteAllTextAsync(Path.Combine(output, step + ".log"), report.Log);
            results.Add(new
            {
                step,
                report.Success,
                report.ExitCode,
                receipt = File.Exists(receipt)
            });
            return report;
        }

        async Task ExpectSuccessAsync(string step)
        {
            var report = await BuildAsync(step);
            Check(report.Success, step + ": " + report.Log);
            await builds.RequireCurrentArtifactsAsync(root, project, report);
            using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(receipt));
            Check(json.RootElement.GetProperty("espressifLayout").GetProperty("target").GetString() == "esp32c3" &&
                json.RootElement.GetProperty("images").GetArrayLength() >= 3, step + ": incomplete IDF receipt");
            const string key = "CMAKE_HOME_DIRECTORY:INTERNAL=";
            var home = File.ReadLines(PathBoundary.Resolve(root, ".build/CMakeCache.txt"))
                .Single(line => line.StartsWith(key, StringComparison.Ordinal))[key.Length..];
            Check(SamePath(home, root), step + ": published CMake HOME points away from the project: " + home);
            using var database = JsonDocument.Parse(await File.ReadAllBytesAsync(PathBoundary.Resolve(root, ".build/compile_commands.json")));
            var command = database.RootElement.EnumerateArray().Single(item => SamePath(item.GetProperty("file").GetString()!, sourceFile));
            var arguments = command.GetProperty("arguments").EnumerateArray().Select(item => item.GetString()!.Replace('\\', '/')).ToArray();
            Check(arguments.Contains(sourceFile.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase) &&
                arguments.Contains("-I" + root.Replace('\\', '/') + "/.build/config", StringComparer.OrdinalIgnoreCase),
                step + ": compile database split a project path containing spaces");
            Check(!Directory.EnumerateFileSystemEntries(PathBoundary.Resolve(stage, empty)).Any(),
                step + ": expected an empty include directory in the workspace");
            Console.WriteLine("PASS " + step);
        }
    }

    private static void CopyInputs(string source, string root)
    {
        // 使用模板源和工程锁，不携带 .build、sdkconfig、Git 历史或用户调试配置。
        foreach (var file in new[] { ".studiox/project.json", "CMakeLists.txt", "sdkconfig.defaults" })

        {
            Copy(file);
        }
        foreach (var name in new[] { "main", "src", "include", "device", "components" })

        {
            if (Directory.Exists(PathBoundary.Resolve(source, name)))
            {
                Copy(name);
            }
        }

        void Copy(string relative)
        {
            var from = PathBoundary.Resolve(source, relative);
            var to = PathBoundary.Resolve(root, relative);
            if (Directory.Exists(from))
            {
                Directory.CreateDirectory(to);
                foreach (var child in Directory.EnumerateFileSystemEntries(from))

                {
                    Copy(relative + "/" + Path.GetFileName(child));
                }
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to);
        }
    }

    private static bool Inside(string root, string path) => SamePath(root, path) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool SamePath(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
        StringComparison.OrdinalIgnoreCase);

    private static void Check(bool passed, string message)
    {
        if (!passed)
        {
            throw new InvalidOperationException(message);
        }
    }
}
