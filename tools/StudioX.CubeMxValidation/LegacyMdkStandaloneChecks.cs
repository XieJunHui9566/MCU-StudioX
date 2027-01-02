using System.Text;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

/// <summary>只使用新建的 F103 工程和私有数据目录。下载、调试验证在连接探针之前结束。</summary>
internal static class LegacyMdkStandaloneChecks
{
    public static async Task<int> RunAsync(string runtime, string output)
    {
        output = Path.GetFullPath(output);
        if (Path.Exists(output))
        {
            throw new InvalidOperationException("Use a fresh validation directory.");
        }
        var root = Directory.CreateDirectory(Path.Combine(output, "用户工程 F103")).FullName;
        string Local(string path) => PathBoundary.Resolve(root, path);
        var data = Directory.CreateDirectory(Path.Combine(output, "data")).FullName;
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var inspector = new ProjectDirectoryInspector(new CubeMxImportService(catalog));
        var builds = new BuildService(catalog, userDataDirectory: data);
        var downloads = new OpenOcdService(catalog);
        var cmake = Local("CMakeLists.txt");
        var descriptor = Local("Keil/blink.uvprojx");
        var archive = Directory.CreateDirectory(Path.Combine(output, "original")).FullName;
        Directory.CreateDirectory(Local("Keil"));
        var (xml, startup) = LegacyMdkChecks.Sample();
        await File.WriteAllTextAsync(descriptor, xml.Replace("GBK", "UTF-8")
            .Replace("main.cpp", "main.c").Replace("<FileType>8", "<FileType>1")
            .Replace("startup_demo.s", "startup_stm32f10x_md.s")
            .Replace("<LDads/>", "<LDads><umfTarg>0</umfTarg><ScatterFile>app.sct</ScatterFile></LDads>"));
        await File.WriteAllTextAsync(Local("Keil/startup_stm32f10x_md.s"), startup);
        await File.WriteAllTextAsync(Local("Keil/app.sct"), """
            LR_IROM1 0x08004000 0xB000 {
              ER_IROM1 0x08004000 0xB000 {
                *.o (RESET, +First)
                *(InRoot$$Sections)
                .ANY (+RO)
              }
              RW_IRAM1 0x20000400 0x4800 { .ANY (+RW +ZI) }
            }
            """);
        await File.WriteAllTextAsync(Local("main.c"), """
            volatile int counter = 1;
            void SystemInit(void) {}
            #ifdef USE_FEATURE
            extern const char *feature(void);
            const char *volatile result;
            #endif
            int main(void) {
                counter++;
                #ifdef USE_FEATURE
                result = feature();
                #endif
                while (1) {}
            }
            """);
        var original = await ProjectSourceSnapshot.HashAsync(root, false, default);
        var open = await inspector.InspectAsync(root);
        if (open.Mdk is not [var target])
        {
            throw new InvalidDataException("Expected one F103 target.");
        }
        var preview = await LegacyMdkService.PreviewAsync(root, target);
        // 模拟选择目标后用户在根目录新建了同名文件，不能覆盖，也不能留下半转换的工程清单。
        const string owned = "# existing user build\n";
        await File.WriteAllTextAsync(cmake, owned);
        await RejectAsync("MDK_OUTPUT", () => LegacyMdkService.PreviewAsync(root, target));
        await RejectAsync("MDK_OUTPUT", () => VendorProjectService.ImportAsync(root, preview));
        if (await File.ReadAllTextAsync(cmake) != owned || File.Exists(Local(".studiox/project.json")))

        {
            throw new InvalidDataException("An existing root CMake or manifest was overwritten.");
        }
        File.Move(cmake, Path.Combine(archive, "CMakeLists.txt"));
        var project = await VendorProjectService.ImportAsync(root, preview);
        if (!File.Exists(cmake) || project.Vendor?.StandaloneCMake != true ||
            LegacyMdkChecks.OriginalInputs(root) != original ||
            ProjectCapabilities.For(project) is not { Build: true, Download: true, Debug: true })

        {
            throw new InvalidDataException("Conversion lost device support or changed original inputs.");
        }
        var script = await File.ReadAllTextAsync(cmake);
        if (script.Contains(root, StringComparison.OrdinalIgnoreCase) ||
            script.Contains(root.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))

        {
            throw new InvalidDataException("Root CMake contains a local path.");
        }

        // 先移出整个旧工程目录，再执行第一次重开和冷构建。不得从已有缓存、旧启动汇编或 Scatter 恢复。
        foreach (var file in new[] { "blink.uvprojx", "app.sct", "startup_stm32f10x_md.s" })

        {
            File.Move(Local("Keil/" + file), Path.Combine(archive, file));
        }
        Directory.Delete(Local("Keil"));
        await ReopenAsync();
        var first = await BuildAsync("initial");
        if (first.Log.Contains("CMake Warning (unused-cli)") || first.Log.Contains("missing .note.GNU-stack") ||
            first.Log.Contains("LOAD segment with RWX permissions"))

        {
            throw new InvalidDataException("Unexpected diagnostics for standalone F103.");
        }
        CheckSegmentFlags(await File.ReadAllBytesAsync(Local(".build/firmware.elf")));
        var options = (await downloads.ConfigurationAsync(root))?.Options ?? throw new InvalidDataException("Missing probe settings.");
        var initial = await downloads.PrepareAsync(root, options);
        if (initial.Configuration.Partition is not { Origin: 0x08004000, Bytes: 0xB000, RamOrigin: 0x20000400, RamBytes: 0x4800 })

        {
            throw new InvalidDataException("The converted application lost its scatter memory bounds.");
        }
        // 即使 Keil 再次生成错误的工程描述，当前固件也不再绑定这些文件。
        Directory.CreateDirectory(Local("Keil"));
        await File.WriteAllTextAsync(descriptor, "broken legacy project");
        await File.WriteAllTextAsync(Local("Keil/app.sct"), "invalid legacy memory map");
        Directory.CreateDirectory(Local("cmake-build-gcc"));
        await File.WriteAllTextAsync(Local("cmake-build-gcc/CMakeCache.txt"), "external build");
        await ReopenAsync();
        await builds.RequireCurrentArtifactsAsync(root, project, first);
        await HardwareDebugPreparer.PrepareAsync(root, downloads);
        File.Move(descriptor, Path.Combine(archive, "broken.uvprojx"));
        File.Move(Local("Keil/app.sct"), Path.Combine(archive, "broken.sct"));
        Directory.Delete(Local("Keil"));

        // 单独修改根入口就应立即撤销旧固件资格；随后再从用户自建的子脚本引用新增源码。
        await File.AppendAllTextAsync(cmake, "\ntarget_compile_definitions(firmware PRIVATE USE_FEATURE=1)\ninclude(feature.cmake)\n");
        await RejectAsync("BUILD_HISTORY_STALE", () => builds.RequireCurrentArtifactsAsync(root, project, first));
        await RejectAsync("DOWNLOAD_BUILD", () => downloads.PrepareAsync(root, options));
        await RejectAsync("DOWNLOAD_BUILD", () => HardwareDebugPreparer.PrepareAsync(root, downloads));
        var included = Local("feature.cmake");
        await File.WriteAllTextAsync(Local("feature.c"), """
            #ifndef USE_FEATURE
            #error Missing user definition
            #endif
            const char *feature(void) { return "ROOT_CMAKE_OK"; }
            """);
        const string feature = "target_sources(firmware PRIVATE feature.c)\n";
        // 外部脚本同样可改宏。用 CMake 解析后的真实命令核对，而非仅扫描根文件的文本。
        await File.WriteAllTextAsync(included, feature + "target_compile_definitions(firmware PRIVATE STM32F407xx)\n");
        await RejectAsync("MDK_CONFLICT", () => builds.BuildAsync(root));
        if (File.Exists(Local(BuildReceipt.RelativePath)))
        {
            throw new InvalidDataException("Device mismatch left a download receipt.");
        }
        await File.WriteAllTextAsync(included, feature + "target_compile_options(firmware PRIVATE -DSTM32F407xx)\n");
        await RejectAsync("MDK_CONFLICT", () => builds.BuildAsync(root));
        await File.WriteAllTextAsync(included, feature);
        var userInputs = await ProjectSourceSnapshot.HashAsync(root, false, default);
        await ReopenAsync();
        var edited = await BuildAsync("edited");
        var binary = await File.ReadAllBytesAsync(Local(".build/firmware.bin"));
        if (binary.AsSpan().IndexOf(Encoding.ASCII.GetBytes("ROOT_CMAKE_OK\0")) < 0 ||
            await ProjectSourceSnapshot.HashAsync(root, false, default) != userInputs)

        {
            throw new InvalidDataException("CMake changes were ignored or user inputs were rewritten.");
        }
        if (await VendorHardwareChecks.RunAsync(runtime, data, root) != 0)

        {
            throw new InvalidDataException("Offline download and debug checks failed.");
        }
        var before = await File.ReadAllBytesAsync(included);
        try
        {
            await File.AppendAllTextAsync(included, "\ntarget_compile_definitions(firmware PRIVATE ANOTHER_SETTING)\n");
            await RejectAsync("DOWNLOAD_BUILD", () => downloads.PrepareAsync(root, options));
        }
        finally
        {
            await File.WriteAllBytesAsync(included, before);
        }
        await builds.RequireCurrentArtifactsAsync(root, project, edited);
        Console.WriteLine("PASS ARM MDK root CMake, conflict protection, detached F103 build, editable sources, stale firmware and offline hardware plans.");
        return 0;

        async Task ReopenAsync()
        {
            var reopened = await inspector.InspectAsync(root, review: true);
            if (reopened.Existing != project || reopened.Mdk != null || reopened.Warning != null ||
                await VendorProjectService.ReadMemoryAsync(root, project, default) != (0x08004000u, 0xB000u, 0x20000400u, 0x4800u))

            {
                throw new InvalidDataException("Reopening depends on Keil files or lost the imported layout.");
            }
        }

        async Task<BuildReport> BuildAsync(string phase)
        {
            var report = await builds.BuildAsync(root);
            await File.WriteAllTextAsync(Path.Combine(output, phase + ".log"), report.Log);
            if (!report.Success)
            {
                throw new InvalidDataException(report.Log);
            }
            await builds.RequireCurrentArtifactsAsync(root, project, report);
            return report;
        }
    }

    // 除了检查诊断，还验证本示例实际生成的 ELF32 程序头，不能靠关闭警告通过。
    private static void CheckSegmentFlags(byte[] elf)
    {
        var offset = BitConverter.ToInt32(elf, 28);
        var count = BitConverter.ToUInt16(elf, 44);
        var stack = false;
        var executable = false;
        for (var i = 0; i < count; ++i, offset += 32)
        {
            var type = BitConverter.ToUInt32(elf, offset);
            var flags = BitConverter.ToUInt32(elf, offset + 24);
            if (type == 0x6474e551)
            {
                stack = flags == 6;
            } // PT_GNU_STACK, RW
            if (type != 1)
            {
                continue;
            }
            if ((flags & 3) == 3)
            {
                throw new InvalidDataException("Writable executable segment.");
            }
            executable |= (flags & 1) != 0;
        }
        if (!stack || !executable)
        {
            throw new InvalidDataException("Missing non-executable stack or executable text segment.");
        }
    }

    private static async Task RejectAsync(string code, Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (StudioXException error) when (error.Code == code)
        {
            return;
        }
        throw new InvalidDataException("Missing conversion guard " + code);
    }
}
