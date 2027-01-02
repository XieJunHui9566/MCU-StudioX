using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudioX.Engine;
using StudioX.Foundation;

internal static class LegacyMdkPathChecks
{
    // 只移动目录，不改源码、工具版本或参数。让路径宏实际进入固件，防止空测试误过。
    internal static async Task<int> RunAsync(string runtime, string output)
    {
        output = Path.GetFullPath(output);
        if (Path.Exists(output))
        {
            throw new InvalidOperationException("Use a fresh validation directory.");
        }
        Directory.CreateDirectory(output);
        ToolWorkspace.Configure(Path.Combine(output, "sessions"));
        var first = await BuildAsync("a", "app", upgrade: true);
        var second = await BuildAsync("longer directory", "中文 工程", upgrade: false);
        foreach (var relative in new[] { "CMakeLists.txt", ".build/firmware.bin", ".build/firmware.hex", ".build/firmware.elf" })
        {
            var left = await File.ReadAllBytesAsync(Path.Combine(first, relative));
            var right = await File.ReadAllBytesAsync(Path.Combine(second, relative));
            if (!left.AsSpan().SequenceEqual(right))
            {
                throw new InvalidDataException("Path-dependent output: " + relative);
            }
            Console.WriteLine($"PASS {relative} {left.Length} bytes {Convert.ToHexString(SHA256.HashData(left))}");
        }
        return 0;

        async Task<string> BuildAsync(string folder, string name, bool upgrade)
        {
            var parent = Directory.CreateDirectory(Path.Combine(output, folder)).FullName;
            var root = Path.Combine(parent, name);
            var keil = Directory.CreateDirectory(Path.Combine(root, "Keil")).FullName;
            var (project, startup) = LegacyMdkChecks.Sample();
            project = project.Replace("<Files>", """
                <Files><File><FileType>1</FileType><FilePath>..\helper.c</FilePath></File>
                <File><FileType>1</FileType><FilePath>..\测试 模块\功能.c</FilePath></File>
                """);
            await File.WriteAllTextAsync(Path.Combine(keil, "demo.uvproj"), project,
                CodePagesEncodingProvider.Instance.GetEncoding(936)!);
            await File.WriteAllTextAsync(Path.Combine(keil, "startup_demo.s"), startup);
            await File.WriteAllTextAsync(Path.Combine(root, "helper.c"), """
                #include <stdint.h>
                const char *volatile observed;
                void observe_local(void);
                void SystemInit(void) { observed = "C=" __FILE__; observe_local(); }
                """);
            var module = Directory.CreateDirectory(Path.Combine(root, "测试 模块")).FullName;
            await File.WriteAllTextAsync(Path.Combine(module, "where.h"), """
                static const char *local = "LOCAL=" __FILE__;
                """);
            var source = Path.Combine(module, "功能.c");
            await File.WriteAllTextAsync(source, """
                #include "where.h"
                extern const char *volatile observed;
                void observe_local(void) {
                    observed = local;
                    observed = "UNIT=" __FILE__;
                    observed = "BASE=" __BASE_FILE__;
                }
                """, new UTF8Encoding(true));
            await File.WriteAllTextAsync(Path.Combine(root, "where.h"), """
                static const char *header = "H=" __FILE__;
                static const char *unit = "BASE=" __BASE_FILE__;
                """);
            await File.WriteAllTextAsync(Path.Combine(root, "main.cpp"), """
                #include "where.h"
                extern "C" const char *volatile observed;
                int main()
                {
                    observed = header;
                    observed = unit;
                    observed = __builtin_FILE();
                    while (1) {}
                }
                """);
            var inputs = await ProjectSourceSnapshot.HashAsync(root, false, default);
            var data = Directory.CreateDirectory(Path.Combine(parent, "data")).FullName;
            var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
            var builds = new BuildService(catalog, userDataDirectory: data);
            var inspector = new ProjectDirectoryInspector(new CubeMxImportService(catalog));
            var open = await inspector.InspectAsync(root);
            if (open.Mdk is not [var target])
            {
                throw new InvalidDataException("Missing MDK target.");
            }
            var preview = await LegacyMdkService.PreviewAsync(root, target);
            ProjectManifest? previous = null;
            if (upgrade)
            {
                // 模拟旧版工程清单和旧派生文件，重开应在原目标上执行一次转换。
                previous = preview with
                {
                    Vendor = preview.Vendor! with
                    {
                        CMakeTarget = null
                    }
                };
                var oldFolder = Directory.CreateDirectory(Path.Combine(root, ".studiox", "mdk")).FullName;
                await JsonStore.WriteAsync(Path.Combine(root, ".studiox", "project.json"), previous);
                const string old = "# previous generated script\n";
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(old)));
                await File.WriteAllTextAsync(Path.Combine(oldFolder, "CMakeLists.txt"), $"# MCU StudioX MDK generated - SHA256 {hash}\n{old}");
                var migration = await inspector.InspectAsync(root);
                if (migration.Existing != previous || migration.Mdk is not [var oldTarget] || oldTarget != target)

                {
                    throw new InvalidDataException("Old MDK import did not restore the original target for migration.");
                }
                preview = await LegacyMdkService.PreviewAsync(root, oldTarget);
            }
            var selected = await VendorProjectService.ImportAsync(root, preview, previous);
            var cmake = Path.Combine(root, "CMakeLists.txt");
            if (selected.Vendor?.StandaloneCMake != true || LegacyMdkChecks.OriginalInputs(root) != inputs)

            {
                throw new InvalidDataException("The original MDK project was modified or conversion did not finish.");
            }
            var current = await File.ReadAllBytesAsync(cmake);
            var report = await builds.BuildAsync(root);
            await File.WriteAllTextAsync(Path.Combine(parent, "build.log"), report.Log);
            if (!report.Success)
            {
                throw new InvalidDataException(report.Log);
            }
            await builds.RequireCurrentArtifactsAsync(root, selected, report);
            if (LegacyMdkChecks.OriginalInputs(root) != inputs ||
                !(await File.ReadAllBytesAsync(cmake)).AsSpan().SequenceEqual(current))

            {
                throw new InvalidDataException("Build modified the original source or the user-owned root CMake file.");
            }
            var bin = await File.ReadAllBytesAsync(Path.Combine(root, ".build", "firmware.bin"));
            foreach (var marker in new[] { "C=./helper.c", "H=./where.h", "BASE=./main.cpp", "\0./main.cpp",
                "UNIT=./测试 模块/功能.c", "BASE=./测试 模块/功能.c", "LOCAL=./测试 模块/where.h" })

            {
                if (bin.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker + "\0")) < 0)

                {
                    throw new InvalidDataException("Missing relative file macro: " + marker);
                }
            }
            using var database = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, ".build", "compile_commands.json")));
            var command = database.RootElement.EnumerateArray().Single(c => Path.GetFullPath(c.GetProperty("file").GetString()!) == source);
            if (!command.GetProperty("arguments").EnumerateArray().Any(a => a.GetString() == source))

            {
                throw new InvalidDataException("Editor database lost the original non-ASCII source.");
            }
            var symbols = await File.ReadAllBytesAsync(Path.Combine(root, ".build", "firmware.elf"));
            foreach (var path in new[] { parent, catalog.RootDirectory })

            {
                if (symbols.AsSpan().IndexOf(Encoding.UTF8.GetBytes(path.Replace('\\', '/'))) >= 0 ||
                                    symbols.AsSpan().IndexOf(Encoding.UTF8.GetBytes(path.Replace('/', '\\'))) >= 0)

                {
                    throw new InvalidDataException("Local path leaked to ELF: " + path);
                }
            }
            return root;
        }
    }
}
