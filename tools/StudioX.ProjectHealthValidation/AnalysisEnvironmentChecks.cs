namespace StudioX.ProjectHealthValidation;

using System.Security.Cryptography;
using System.Text.Json;
using StudioX.Application.CodeIntelligence;
using StudioX.Application.Health;
using StudioX.Engine;
using StudioX.Foundation;

internal static class AnalysisEnvironmentChecks
{
    internal static async Task RunAsync(string root, ProjectManifest project, ToolsetCatalog catalog,
        ProjectHealthService service, Action<bool, string> check)
    {
        var toolRoot = Path.Combine(catalog.RootDirectory, project.ToolsetId, project.ToolsetVersion);
        var tools = new ResolvedToolset(await JsonStore.ReadAsync<ToolsetManifest>(Path.Combine(toolRoot, "toolset.json")), toolRoot, "offline-fixture")
            .ForEspressifTarget(project.Espressif!.Target);
        var build = Path.Combine(root, ".build");
        Directory.CreateDirectory(build);
        var database = Path.Combine(build, "compile_commands.json");
        var config = Path.Combine(build, "config", "sdkconfig.json");
        var identity = Path.Combine(build, "studiox-idf-runtime.json");
        var report = await service.InspectAsync(root);
        check(report.Checks.Any(item => item.Code == "HEALTH_ANALYSIS" && item.Action == HealthAction.Configure), "unconfigured SDK has an explicit configure action");
        async Task Database(string working, string compiler) => await JsonStore.WriteAsync(database, new[] { new {
            directory = working, file = Path.Combine(root, "src/main.c"), arguments = new[] { compiler, "-c", Path.Combine(root, "src/main.c") } } });
        await Database(root, tools.Tool("gcc"));
        var inputs = new[] { ".studiox/project.json", "sdkconfig", ".build/compile_commands.json" }
            .ToDictionary(relative => relative, relative => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, relative)))));
        var normal = await AnalysisEnvironmentInspector.InspectAsync(root, project, tools);
        check(normal.CanUseDatabase && normal.TranslationUnits == 1, "analysis accepts an owned native database with the locked compiler");
        check(inputs.All(pair => pair.Value == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, pair.Key))))), "analysis inspection leaves project, SDK configuration and native database unchanged");
        if (OperatingSystem.IsWindows())
        {
            var data = Path.Combine(Path.GetDirectoryName(root)!, "IDF 数据目录");
            var mirror = EspressifWorkspacePath.Project(data, root);
            var cache = Path.Combine(build, "CMakeCache.txt");
            var legacy = new ProjectHealthService(catalog, new BuildService(catalog, userDataDirectory: data));
            await File.WriteAllTextAsync(cache, "CMAKE_HOME_DIRECTORY:INTERNAL=" + mirror.Replace('\\', '/') + "\n");
            var before = await File.ReadAllBytesAsync(cache);
            var legacyReport = await legacy.InspectAsync(root);
            check(legacyReport.CanBuild && !legacyReport.Checks.Any(item => item.Code == "LANGUAGE_CACHE_PROJECT") &&
                (await AnalysisEnvironmentInspector.InspectAsync(root, project, tools, default, data)).CanUseDatabase,
                "the old IDF mirror belongs to this project in the selected user data directory");
            var after = await File.ReadAllBytesAsync(cache);
            check(!Directory.Exists(mirror) && before.SequenceEqual(after),
                "legacy inspection neither recreates a removed mirror nor rewrites the CMake cache");
            check((await AnalysisEnvironmentInspector.InspectAsync(root, project, tools, default, data + "-other")).Issues
                .Any(item => item.Code == "LANGUAGE_CACHE_PROJECT"), "the same mirror key in another data directory is rejected");
            check((await AnalysisEnvironmentInspector.InspectAsync(root, project with
            {
                Espressif = null
            }, tools, default, data)).Issues
                .Any(item => item.Code == "LANGUAGE_CACHE_PROJECT"), "other backends cannot claim an IDF mirror");
            var description = Path.Combine(build, "project_description.json");
            await JsonStore.WriteAsync(description, new
            {
                project_path = mirror,
                target = "esp32",
                idf_path = Path.Combine(root, "wrong-sdk")
            });
            var rejected = await AnalysisEnvironmentInspector.InspectAsync(root, project, tools, default, data);
            check(new[] { "LANGUAGE_CACHE_PROJECT", "LANGUAGE_CACHE_TARGET", "LANGUAGE_CACHE_SDK" }
                .All(code => rejected.Issues.Any(item => item.Code == code)),
                "a valid legacy CMake home cannot override the published project, target or SDK identity");
            File.Delete(description);
            await File.WriteAllTextAsync(cache, "CMAKE_HOME_DIRECTORY:INTERNAL=" + EspressifWorkspacePath.Project(data, root + "-copy") + "\n");
            // 迁移后只需确认缓存归属。故意损坏旧数据库，若仍解析它就会产生额外诊断。
            await File.WriteAllTextAsync(database, "{ stale database");
            var foreign = await legacy.InspectAsync(root);
            check(foreign.CanBuild && foreign.Checks.Any(item => item.Code == "HEALTH_CACHE_PROJECT" &&
                item.State == HealthState.Warning && item.Action == HealthAction.ResetCache) &&
                foreign.Checks.Any(item => item.Code == "LANGUAGE_CACHE_PROJECT") &&
                !foreign.Checks.Any(item => item.Code == "LANGUAGE_DATABASE_INVALID"),
                "Windows IDF can rebuild in its private workspace without parsing another project's database");
            File.Delete(cache);
            await Database(root, tools.Tool("gcc"));
            await JsonStore.WriteAsync(identity, new
            {
                projectDirectory = root + "-copy"
            });
            Directory.CreateDirectory(Path.GetDirectoryName(config)!);
            await File.WriteAllTextAsync(config, "{ stale sdkconfig");
            var stale = await AnalysisEnvironmentInspector.InspectAsync(root, project, tools, default, data);
            check(!stale.CanUseDatabase && stale.TranslationUnits == 0 &&
                stale.Issues.Any(item => item.Code == "LANGUAGE_CACHE_PROJECT") &&
                !stale.Issues.Any(item => item.Code == "LANGUAGE_DATABASE_INVALID"),
                "a relocated runtime alone stops analysis before reading stale generated SDK settings");
            File.Delete(identity);
            File.Delete(config);
            await JsonStore.WriteAsync(database, new[] { "main.c", "other.c" }.Select(file => new
            {
                directory = Path.GetDirectoryName(root)!,
                file,
                arguments = new[] { tools.Tool("gcc"), "@obsolete.rsp" }
            }));
        }
        else
        {
            await Database(Path.GetDirectoryName(root)!, tools.Tool("gcc"));
        }
        report = await service.InspectAsync(root);
        check(report.Checks.Any(item => item.Code == "LANGUAGE_DATABASE_PROJECT" && item.Action == HealthAction.ResetCache &&
            item.RawDiagnostic.Contains("directory=")) &&
            !report.Checks.Any(item => item.Code is "LANGUAGE_DATABASE_INVALID" or "LANGUAGE_ESPRESSIF_RESPONSE"),
            "foreign working directories offer cache preview without expanding old response files");
        await Database(root, Path.Combine(root, "old-runtime/gcc.exe"));
        report = await service.InspectAsync(root);
        check(report.Checks.Any(item => item.Code == "LANGUAGE_DATABASE_TOOLSET" && item.RawDiagnostic.Contains("old-runtime")), "database from another compiler is distinguished from missing source headers");
        await Database(root, tools.Tool("gcc"));
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        async Task Config(object value) => await File.WriteAllTextAsync(config, JsonSerializer.Serialize(value));
        await Config(new
        {
            IDF_TARGET = "esp32",
            LIBC_PICOLIBC = false
        });
        report = await service.InspectAsync(root);
        check(report.Checks.Any(item => item.Code == "LANGUAGE_CACHE_TARGET" && item.State == HealthState.Warning), "generated target mismatch pauses analysis without inventing a firmware build failure");
        await Config(new
        {
            IDF_TARGET = "esp32s3",
            LIBC_PICOLIBC = true
        });
        report = await service.InspectAsync(root);
        check(report.Checks.Any(item => item.Code == "LANGUAGE_ESPRESSIF_LIBC" && item.Action == HealthAction.Tools && item.ToolsetVersion == "5.5.4"), "missing selected libc points to the exact locked tool version");
        await Config(new
        {
            IDF_TARGET = "esp32s3",
            LIBC_PICOLIBC = false,
            TEST_BOOL = true,
            TEST_NUMBER = 16,
            TEST_STRING = "fixture"
        });
        await File.WriteAllTextAsync(Path.Combine(root, "sdkconfig"), "CONFIG_IDF_TARGET=\"esp32s3\"\nCONFIG_TEST_BOOL=y\nCONFIG_TEST_NUMBER=0x10\nCONFIG_TEST_STRING=\"fixture\"\nCONFIG_OLD_ALIAS=y\n");
        check((await AnalysisEnvironmentInspector.InspectAsync(root, project, tools)).CanUseDatabase, "sdkconfig booleans, hex numbers, strings and deprecated aliases compare without guessed migration");
        await File.WriteAllTextAsync(Path.Combine(root, "sdkconfig"), "CONFIG_IDF_TARGET=\"esp32s3\"\n# CONFIG_TEST_BOOL is not set\n");
        report = await service.InspectAsync(root);
        check(report.Checks.Any(item => item.Code == "LANGUAGE_SDKCONFIG_CHANGED" && item.Action == HealthAction.Configure), "edited sdkconfig offers reconfiguration before stale generated macros are used");
        await File.WriteAllTextAsync(Path.Combine(root, "sdkconfig"), "CONFIG_IDF_TARGET=\"esp32s3\"\n");
        await JsonStore.WriteAsync(identity, new
        {
            projectDirectory = root,
            toolsetDirectory = tools.RootDirectory,
            sdk = project.Espressif,
            buildSettings = new ProjectBuildSettings(),
            moduleSettings = new EspressifModuleSettings()
        });
        await JsonStore.WriteAsync(Path.Combine(root, ProjectBuildSettings.RelativePath), new ProjectBuildSettings(Optimization: CompilerOptimization.O0));
        report = await service.InspectAsync(root);
        check(report.Checks.Any(item => item.Code == "LANGUAGE_CONFIG_CHANGED" && item.Action == HealthAction.Configure), "changed engineering settings have a concrete configuration refresh action");
        await JsonStore.WriteAsync(Path.Combine(root, ProjectBuildSettings.RelativePath), new ProjectBuildSettings());
        await JsonStore.WriteAsync(identity, new
        {
            projectDirectory = root,
            toolsetDirectory = Path.Combine(root, "old-tools"),
            sdk = project.Espressif
        });
        check((await AnalysisEnvironmentInspector.InspectAsync(root, project, tools)).Issues.Any(item => item.Code == "LANGUAGE_CACHE_TOOLSET"), "runtime relocation is detected even when the old compiler still exists");
        await File.WriteAllTextAsync(database, "{ broken json");
        report = await service.InspectAsync(root);
        check(report.Checks.Any(item => item.Code == "LANGUAGE_DATABASE_INVALID" && item.RawDiagnostic.Contains("Json")), "malformed database retains its raw parser exception");
        await Database(root, tools.Tool("gcc"));
        await JsonStore.WriteAsync(identity, new
        {
            projectDirectory = root,
            toolsetDirectory = tools.RootDirectory,
            sdk = project.Espressif
        });
        check((await AnalysisEnvironmentInspector.InspectAsync(root, project, tools)).CanUseDatabase, "repaired inputs restore native analysis readiness");
        var flags = Path.Combine(build, "toolchain", "cflags");
        Directory.CreateDirectory(Path.GetDirectoryName(flags)!);
        Directory.CreateDirectory(Path.Combine(build, "specs"));
        await File.WriteAllTextAsync(flags, "-DTEST_RESPONSE=1\n");
        await File.WriteAllTextAsync(Path.Combine(build, "specs", "picolibc.specs"), "retained old specs");
        var bootFlags = Path.Combine(build, "bootloader", "toolchain", "cflags");
        Directory.CreateDirectory(Path.GetDirectoryName(bootFlags)!);
        Directory.CreateDirectory(Path.Combine(build, "bootloader", "specs"));
        await File.WriteAllTextAsync(bootFlags, "-specs=\"" + Path.Combine(root, "old-build", "picolibc.specs").Replace('\\', '/') + "\"\n");
        check((await service.InspectAsync(root)).Checks.Any(item => item.Code == "LANGUAGE_CACHE_SPECS" && item.Action == HealthAction.ResetCache), "bootloader response files expose stale absolute specs paths before native compilation");
        await File.WriteAllTextAsync(bootFlags, "-DTEST_BOOT=1\n");
        await JsonStore.WriteAsync(database, new[] { new { directory = root, file = Path.Combine(root, "src/main.c"), arguments = new[] { tools.Tool("gcc"), "@" + flags, "-c", Path.Combine(root, "src/main.c") } } });
        var response = await AnalysisEnvironmentInspector.InspectAsync(root, project, tools);
        check(response.CanUseDatabase && response.ResponseFiles.Contains(flags), "response arguments are read as bounded data and their paths remain observable");
        await File.WriteAllTextAsync(flags, "@\"" + flags.Replace('\\', '/') + "\"\n");
        check((await service.InspectAsync(root)).Checks.Any(item => item.Code == "LANGUAGE_ESPRESSIF_RESPONSE" && item.RawDiagnostic.Contains("循环")), "response recursion is diagnosed without unbounded expansion");
        var repairPlan = await service.PreviewCacheRepairAsync(root);
        check(repairPlan.Entries.Any(entry => entry.RelativePath == ".build/toolchain") && repairPlan.Entries.Any(entry => entry.RelativePath == ".build/specs") &&
            repairPlan.Entries.Any(entry => entry.RelativePath == ".build/bootloader/toolchain"), "SDK repair preview includes app and bootloader generated flags and specs");
        var backup = await service.RepairCacheAsync(repairPlan);
        check(File.Exists(Path.Combine(backup, "toolchain", "cflags")) && await File.ReadAllTextAsync(Path.Combine(backup, "specs", "picolibc.specs")) == "retained old specs", "SDK parameter repair preserves original response and specs content");
    }
}
