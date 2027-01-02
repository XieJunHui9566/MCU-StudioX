using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using StudioX.Engine;
using StudioX.Foundation;

internal static class VendorRegenerationChecks
{
    // 模拟厂商重新导出产生的文件变化。只修改新副本，不执行图形工具、工程脚本或下载程序。
    public static async Task<int> RunAsync(string runtime, string output, string[] examples)
    {
        output = Path.GetFullPath(output);
        var inputs = examples.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).ToArray();
        if (inputs.Length == 0 || Path.Exists(output) || inputs.Any(path =>
            !Directory.Exists(path) || output.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))

        {
            throw new InvalidOperationException("Select exported projects and a new, separate output directory.");
        }
        var data = Directory.CreateDirectory(Path.Combine(output, "data")).FullName;
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var builds = new BuildService(catalog, userDataDirectory: data);
        var inspector = new ProjectDirectoryInspector(new CubeMxImportService(catalog));
        for (var i = 0; i < inputs.Length; i++)
        {
            var root = Path.Combine(output, "再次生成 " + i);
            await ProjectSourceSnapshot.CopyAsync(inputs[i], root, default);
            var vendor = (await inspector.InspectAsync(root)).Vendor ?? throw new InvalidOperationException(inputs[i]);
            var project = await VendorProjectService.ImportAsync(root, await VendorProjectService.PreviewAsync(root, vendor));
            await CheckAsync(root, vendor, project, builds, inspector);
        }
        return 0;
    }

    private static async Task CheckAsync(string root, VendorProjectInspection vendor, ProjectManifest project,
        BuildService builds, ProjectDirectoryInspector inspector)
    {
        string Local(string path) => PathBoundary.Resolve(root, path);
        var entry = Local(project.EntryFile!);
        var directory = Path.GetDirectoryName(entry)!;
        var driver = Path.Combine(directory, "sx_generated.c");
        var user = Path.Combine(directory, "sx_user.h");
        var descriptor = Local(vendor.ConfigurationFile);
        var standalone = project.Vendor?.StandaloneCMake == true;
        var list = standalone ? Local("CMakeLists.txt") : vendor.Generator switch
        {
            "GD32 Embedded Builder" => Local(".cproject"),
            "AT32 Work Bench" => Local("Makefile"),
            _ => throw new InvalidOperationException(vendor.Generator)
        };
        Check(!File.Exists(driver) && !File.Exists(user), "Test file name already in use.");
        File.WriteAllText(user, "#define SX_USER_VALUE 0x13579bdu\n");
        await builds.SaveSettingsAsync(root, new(DebugInfo: CompilerDebugInfo.Standard));
        var retained = new[] { user, Local(".studiox/project.json"), Local(ProjectBuildSettings.RelativePath) }
            .ToDictionary(path => path, File.ReadAllBytes);
        var generated = new[] { entry, descriptor, list }.ToDictionary(path => path, File.ReadAllBytes);
        var original = await BuildAsync();
        if (standalone)
        {
            // 重导出打断了旧的 MDK 写入，也不能再影响用户维护的 CMake 工程。
            var mdk = Local(vendor.BuildFiles.Single(f => f.EndsWith(".uvprojx", StringComparison.OrdinalIgnoreCase)));
            generated.Add(mdk, File.ReadAllBytes(mdk));
            File.WriteAllText(mdk, "<interrupted");
            await builds.RequireCurrentArtifactsAsync(root, project, original.Report);
        }
        File.AppendAllText(descriptor, "\n");
        await ExpectStaleAsync(original.Report);

        var main = File.ReadAllText(entry);
        var body = Regex.Match(main, @"\bint\s+main\s*\(\s*(?:void)?\s*\)\s*\{");
        Check(body.Success, "Expected a generated C main().");
        File.WriteAllText(entry, main.Insert(body.Index + body.Length,
            "\n    extern void sx_generated_init(void);\n    sx_generated_init();"));
        File.WriteAllText(driver, """
            #include "sx_user.h"
            volatile unsigned sx_generated_value;
            void sx_generated_init(void) { sx_generated_value = SX_USER_VALUE; }
            """);
        if (standalone)
        {
            var relative = Path.GetRelativePath(root, driver).Replace('\\', '/');
            File.AppendAllText(list, $"\ntarget_sources(firmware PRIVATE [=[{relative}]=])\n");
        }
        else if (vendor.Generator == "AT32 Work Bench")
        {
            var make = File.ReadAllText(list);
            var field = Regex.Match(make, @"(?m)^C_SOURCES[ \t]*=");
            Check(field.Success, "Expected Work Bench C_SOURCES.");
            File.WriteAllText(list, make.Insert(field.Index + field.Length, " " + Path.GetRelativePath(root, driver).Replace('\\', '/')));
        }
        // GD32EB 的 CDT 源目录自动纳入新 .c 文件，无需更改 .cproject。
        var added = await BuildAsync();
        Check(added.Image != original.Image && added.Units.SetEquals(original.Units.Append(driver)),
            "New driver missing from image or compilation database.");

        // 模拟生成中断：仍然引用驱动，但该文件已消失。旧镜像和私有构建目录的残留对象都不能顶替它。
        File.Delete(driver);
        await ExpectStaleAsync(added.Report);
        try
        {
            var failed = await builds.BuildAsync(root);
            Check(!failed.Success && failed.Log.Contains("sx_generated"), "Unexpected interrupted build result: " + failed.Log);
        }
        catch (StudioXException ex) when (ex.Code == "VENDOR_INPUT" && ex.Message.Contains("sx_generated.c"))
        {
        }
        Check(!File.Exists(Local(BuildReceipt.RelativePath)), "Interrupted build retained a download receipt.");
        CheckRetained();

        foreach (var (path, bytes) in generated)
        {
            File.WriteAllBytes(path, bytes);
        }
        var restored = await BuildAsync();
        Check(restored.Image == original.Image && restored.Units.SetEquals(original.Units),
            "Removed driver remained in image or compilation database.");
        Console.WriteLine($"PASS {project.DeviceId} regeneration, added/removed driver, stale receipt, recovery and user inputs.");

        async Task<(BuildReport Report, string Image, HashSet<string> Units)> BuildAsync()
        {
            var before = await ProjectSourceSnapshot.HashAsync(root, false, default);
            var report = await builds.BuildAsync(root);
            Check(report.Success, report.Log);
            await builds.RequireCurrentArtifactsAsync(root, project, report);
            Check(await ProjectSourceSnapshot.HashAsync(root, false, default) == before, "Build modified exported files.");
            Check((await inspector.InspectAsync(root)).Existing == project, "Regeneration lost the imported project.");
            CheckRetained();
            using var database = JsonDocument.Parse(File.ReadAllBytes(Local(".build/compile_commands.json")));
            var units = database.RootElement.EnumerateArray().Select(item => Path.GetFullPath(item.GetProperty("file").GetString()!))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Check(units.Contains(entry) && units.Contains(driver) == File.Exists(driver), "Incorrect source mapping.");
            return (report, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Local(".build/firmware.bin")))), units);
        }

        async Task ExpectStaleAsync(BuildReport report)
        {
            try
            {
                await builds.RequireCurrentArtifactsAsync(root, project, report);
            }
            catch (StudioXException ex) when (ex.Code == "BUILD_HISTORY_STALE")
            {
                return;
            }
            throw new InvalidOperationException($"Stale image accepted for {project.DeviceId}.");
        }

        void CheckRetained()
        {
            foreach (var (path, bytes) in retained)

            {
                Check(File.ReadAllBytes(path).SequenceEqual(bytes), "Changed user file or IDE settings: " + path);
            }
        }

        void Check(bool valid, string message)
        {
            if (!valid)
            {
                throw new InvalidOperationException(project.DeviceId + ": " + message);
            }
        }
    }
}
