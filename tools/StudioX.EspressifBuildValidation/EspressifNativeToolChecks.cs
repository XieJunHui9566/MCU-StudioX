using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using StudioX.Engine;
using StudioX.Foundation;

internal static class EspressifNativeToolChecks
{
    internal static async Task<int> RunAsync(ToolsetCatalog catalog, string source, string output)
    {
        var root = Path.Combine(output, "project with spaces");
        if (Directory.Exists(root))
        {
            throw new ArgumentException("Use a new native-path validation directory.");
        }
        var data = Path.Combine(output, "data");
        ToolWorkspace.Configure(data);
        var builds = new BuildService(catalog, userDataDirectory: data);
        var checks = new List<string>();
        var manifest = await ProjectService.ReadAsync(source);
        if (manifest.Espressif is not { Framework: "esp-idf", Target: "esp32s3" })
        {
            throw new ArgumentException("Use the bound ESP32-S3 ESP-IDF project.");
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.Split(Path.DirectorySeparatorChar)[0] is ".build" or ".git")
            {
                continue;
            }
            var destination = PathBoundary.Resolve(root, relative.Replace('\\', '/'));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        Directory.CreateDirectory(Path.Combine(root, "include"));
        var tools = (await catalog.ResolveAsync(manifest.ToolsetId, manifest.ToolsetVersion, manifest.CompilerId)).ForEspressifTarget("esp32s3");
        var initialized = await new ProcessRunner().RunAsync(new(tools.Tool("git"),
            ["-c", "init.templateDir=", "init", "--initial-branch=main", "."], root, TimeSpan.FromSeconds(30),
            ToolsetEnvironment.Create(tools)));
        Check(initialized.Success, "validation project has an independent unborn Git repository: " + initialized.StandardOutput.Trim() + initialized.StandardError.Trim());
        var protectedFiles = Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(root, path).StartsWith(".studiox" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .ToDictionary(path => path, Hash);
        var previous = Environment.GetEnvironmentVariable("XTENSA_GNU_CONFIG");
        try
        {
            // 仅污染本次测试进程；不得改用户或系统环境，也不能让另一目标的动态配置泄漏进 IDF。
            Environment.SetEnvironmentVariable("XTENSA_GNU_CONFIG", "intentional-mismatched-xtensa-config.so");
            var report = await builds.BuildAsync(root, new ProgressText());
            await File.WriteAllTextAsync(Path.Combine(output, "native-build.log"), report.Log);
            Check(report.Success && report.ExitCode == 0, "space-containing project and installed SDK build successfully with contaminated ambient Xtensa variable");
            Check(!report.Log.Contains("pointed different files", StringComparison.Ordinal), "compiler dynamic configuration conflict is absent");
            if (OperatingSystem.IsWindows())
            {
                var mirror = EspressifWorkspacePath.Project(data, root);
                Check(Directory.Exists(mirror) && !Directory.Exists(Path.Combine(mirror, ".git")),
                    "the private project does not copy user Git metadata");
                if (manifest.Espressif.SdkVersion == "5.5.4")
                {
                    var gdb = Path.Combine(mirror, ".build", "gdbinit");
                    var symbols = await File.ReadAllTextAsync(Path.Combine(gdb, "symbols"));
                    var connect = await File.ReadAllTextAsync(Path.Combine(gdb, "connect"));
                    Check(!report.Log.Contains("ESP_ROM_ELF_DIR environment variable is not defined", StringComparison.Ordinal)
                        && !report.Log.Contains("Error while generating esp_rom gdbinit", StringComparison.Ordinal),
                        "optional ESP ROM symbols do not trigger a Python exception");
                    Check(symbols.Contains("bootloader.elf", StringComparison.Ordinal)
                        && symbols.Contains("file ", StringComparison.Ordinal)
                        && connect.Contains("target remote :3333", StringComparison.Ordinal)
                        && connect.Contains("thbreak app_main", StringComparison.Ordinal)
                        && File.Exists(Path.Combine(gdb, "py_extensions")),
                        "ESP-IDF still generates the target debug setup and application and bootloader symbols");
                    var rom = "esp32s3_rev0_rom.elf";
                    var supplied = tools.Manifest.ResourceDirectories?.TryGetValue("rom-elfs", out var roms) == true
                        && tools.Manifest.Sha256.ContainsKey(roms + "/" + rom);
                    Check(supplied ? symbols.Contains(rom, StringComparison.Ordinal)
                        : !symbols.Contains("_rom.elf", StringComparison.Ordinal) && report.Log.Contains("GDB 初始化跳过 ROM 符号", StringComparison.Ordinal),
                        "ROM symbols come only from the locked component and missing symbols are explained");
                }
            }
            else
            {
                Check(report.Log.Contains("Git repository has no commits; skipping revision lookup", StringComparison.Ordinal), "unborn repository uses the IDF default without creating a commit");
            }
            Check(await ProjectVersionAsync() == "1", "unborn repository firmware version matches the SDK default");
            // Windows 使用已锁定的通用 Xtensa 驱动，芯片选择由 SO 与多库参数完成。
            string ExpectedCompiler(string role) => OperatingSystem.IsWindows()
                ? Path.Combine(Path.GetDirectoryName(tools.Tool(role))!, role == "gxx" ? "xtensa-esp-elf-g++.exe" : "xtensa-esp-elf-gcc.exe")
                : tools.Tool(role);
            foreach (var subproject in new[] { ".build", ".build/bootloader" })
            {
                var cache = await File.ReadAllLinesAsync(PathBoundary.Resolve(root, subproject + "/CMakeCache.txt"));
                foreach (var (language, role) in new[] { ("C", "gcc"), ("CXX", "gxx"), ("ASM", "gcc") })
                {
                    var prefix = "CMAKE_" + language + "_COMPILER:FILEPATH=";
                    var path = cache.Single(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
                    var expected = ExpectedCompiler(role);
                    Check(Path.GetFileName(path) == Path.GetFileName(expected) && !path.Any(char.IsWhiteSpace), subproject + " " + language + " compiler preserves full executable basename without spaces");
                    Check(EspressifPathIdentity.NormalizePath(path).Equals(EspressifPathIdentity.NormalizePath(expected), StringComparison.OrdinalIgnoreCase), subproject + " " + language + " compiler is the locked target file");
                }
                var rules = await File.ReadAllTextAsync(PathBoundary.Resolve(root, subproject + "/CMakeFiles/rules.ninja"));
                Check(rules.Contains(Path.GetFileName(ExpectedCompiler("gcc")), StringComparison.Ordinal), subproject + " Ninja commands retain the compiler filename");
                if (OperatingSystem.IsWindows())
                {
                    var graph = PathBoundary.Resolve(root, subproject + "/build.ninja");
                    Check(File.ReadLines(graph).Any(line => line.Contains("-mdynconfig=xtensa_esp32s3.so", StringComparison.Ordinal)),
                        subproject + " Ninja uses the ESP32-S3 dynamic configuration for multilib selection");
                }
            }
            using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, ".build/studiox-build-receipt.json")));
            Check(receipt.RootElement.GetProperty("images").GetArrayLength() >= 3, "application, partition table and bootloader artifacts have a validated build receipt");
            foreach (var (path, hash) in protectedFiles)
            {
                Check(Hash(path) == hash, "preserve input " + Path.GetRelativePath(root, path));
            }
            var incremental = await builds.BuildAsync(root, new ProgressText());
            await File.WriteAllTextAsync(Path.Combine(output, "incremental-build.log"), incremental.Log);
            Check(incremental.Success && !incremental.Log.Contains("构建环境已变化", StringComparison.Ordinal), "subsequent build reuses native cache without compiler-change reset");
            if (OperatingSystem.IsWindows() && manifest.Espressif.SdkVersion == "5.5.4")
            {
                foreach (var subproject in new[] { ".build", ".build/bootloader" })
                {
                    var directory = PathBoundary.Resolve(root, subproject);
                    const string flag = "-mdynconfig=xtensa_esp32s3.so";
                    var cache = await File.ReadAllLinesAsync(Path.Combine(directory, "CMakeCache.txt"));
                    Check(!cache.Any(line => Regex.IsMatch(line, "^CMAKE_(C|CXX|ASM)_FLAGS:") && line.Contains(flag, StringComparison.Ordinal)),
                        subproject + " does not re-import the chip selection from the CMake cache");
                    foreach (var name in new[] { "cflags", "cxxflags", "asmflags" })

                    {
                        Check(!File.ReadLines(Path.Combine(directory, "toolchain", name)).Contains(flag, StringComparer.Ordinal),
                                                    subproject + " " + name + " does not duplicate the explicit Ninja chip selection");
                    }
                }
            }
            var cmake = Path.Combine(root, "CMakeLists.txt");
            var originalCmake = await File.ReadAllTextAsync(cmake);
            try
            {
                await File.WriteAllTextAsync(cmake, "set(PROJECT_VER \"4.5.6\")\n" + originalCmake);
                await CheckVersionAsync("4.5.6", "explicit PROJECT_VER");
                await File.WriteAllTextAsync(cmake, originalCmake);
                await File.WriteAllTextAsync(Path.Combine(root, "version.txt"), "5.6.7\n");
                await CheckVersionAsync("5.6.7", "version.txt");
                File.Delete(Path.Combine(root, "version.txt"));
                var versionCmake = Regex.Replace(originalCmake, @"(?m)^project\(([^\r\n()]*)\)", "project($1 VERSION 6.7.8)");
                if (versionCmake == originalCmake)
                {
                    throw new InvalidOperationException("Version validation needs a plain project() declaration.");
                }
                await File.WriteAllTextAsync(cmake, versionCmake);
                await CheckVersionAsync("6.7.8", "project(VERSION)");
            }
            finally
            {
                await File.WriteAllTextAsync(cmake, originalCmake);
                File.Delete(Path.Combine(root, "version.txt"));
            }
            _ = await catalog.ResolveAsync(manifest.ToolsetId, manifest.ToolsetVersion, manifest.CompilerId, forceVerification: true);
            Check(true, "SDK and all toolchain files still match the original hash manifest after build");
            await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new
            {
                status = "passed",
                count = checks.Count,
                checks,
                hardwareConnected = false
            }, JsonStore.Options));
            Console.WriteLine("PASS " + checks.Count + " native path and build checks.");
            return 0;
        }
        finally
        {
            Environment.SetEnvironmentVariable("XTENSA_GNU_CONFIG", previous);
        }

        static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        void Check(bool passed, string message)
        {
            if (!passed)
            {
                throw new InvalidOperationException(message);
            }
            checks.Add(message);
            Console.WriteLine("PASS " + message);
        }
        async Task<string> ProjectVersionAsync()
        {
            using var description = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, ".build/project_description.json")));
            return description.RootElement.GetProperty("project_version").GetString()!;
        }
        async Task CheckVersionAsync(string expected, string label)
        {
            var configured = await builds.ConfigureAsync(root);
            await File.WriteAllTextAsync(Path.Combine(output, "version-" + expected + ".log"), configured.Log);
            Check(configured.Success && await ProjectVersionAsync() == expected, label + " retains the user's firmware version in an unborn repository");
        }
    }
}
