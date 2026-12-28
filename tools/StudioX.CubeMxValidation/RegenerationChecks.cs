using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;

internal static class RegenerationChecks
{
    public static async Task<int> RunAsync(string runtime, string directory, bool unicode)
    {
        var destination = Path.GetFullPath(directory);
        if (Directory.Exists(destination))
        {
            throw new InvalidOperationException("Use a new check directory.");
        }
        var root = Path.Combine(destination, unicode ? "重新生成 工程" : "regenerated project");
        string FilePath(string path) => Path.GetFullPath(path, root);
        Directory.CreateDirectory(FilePath("cmake/stm32cubemx"));
        const string ioc = "Mcu.CPN=STM32F103C8T6\nProjectManager.ProjectName=Regenerated\n";
        await File.WriteAllTextAsync(FilePath("Regenerated.ioc"), ioc);
        await File.WriteAllTextAsync(FilePath(".mxproject"), "[PreviousGenFiles]\nSourceFileListSize=1\n");
        await File.WriteAllTextAsync(FilePath("cmake/gcc-arm-none-eabi.cmake"), """
            set(CMAKE_SYSTEM_NAME Generic)
            set(CMAKE_SYSTEM_PROCESSOR arm)
            set(CMAKE_C_COMPILER arm-none-eabi-gcc)
            set(CMAKE_TRY_COMPILE_TARGET_TYPE STATIC_LIBRARY)
            set(CMAKE_EXECUTABLE_SUFFIX_C .elf)
            set(CMAKE_C_FLAGS "-mcpu=cortex-m3 -mthumb")
            """);
        await File.WriteAllTextAsync(FilePath("CMakePresets.json"), """
            {"version":4,"include":["cmake/defaults.json"],
             "configurePresets":[{"name":"Debug","inherits":"base","cacheVariables":{"CMAKE_BUILD_TYPE":"Debug"}}]}
            """);
        const string defaults = """
            {"version":4,"configurePresets":[{"name":"base","hidden":true,"generator":"Ninja","cacheVariables":{"GENERATE_PIN":"ON"}}]}
            """;
        var preset = FilePath("cmake/defaults.json");
        await File.WriteAllTextAsync(preset, defaults);
        const string cmake = """
            cmake_minimum_required(VERSION 3.24)
            project(Regenerated LANGUAGES C)
            add_executable(app main.c)
            target_link_options(app PRIVATE -nostdlib -Wl,-e,main)
            add_subdirectory(cmake/stm32cubemx)
            if(GENERATE_PIN)
                file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/app.bin" "CUSTOM_IMAGE")
            endif()
            """;
        await File.WriteAllTextAsync(FilePath("CMakeLists.txt"), cmake);
        var generated = FilePath("cmake/stm32cubemx/CMakeLists.txt");
        const string drivers = """
            add_library(hal OBJECT driver.c)
            target_link_libraries(app PRIVATE hal)
            target_compile_definitions(app PRIVATE PIN=1 STM32F103xB)
            """;
        var driver = FilePath("cmake/stm32cubemx/driver.c");
        await File.WriteAllTextAsync(driver, "int hardware(void) { return 1; }\n");
        var timestamp = File.GetLastWriteTimeUtc(driver);
        await File.WriteAllTextAsync(generated, drivers);
        const string source = "volatile int pin; int main(void) { while (1) { pin = PIN; } }\n";
        await File.WriteAllTextAsync(FilePath("main.c"), source);
        var data = Path.Combine(destination, "user-data");
        await using var services = new WorkbenchService(runtime, data);
        var project = await services.CubeMx.ImportAsync(root, "Debug");
        var receipt = FilePath(".build/studiox-build-receipt.json");
        var custom = FilePath(".build/app.bin");
        async Task<BuildReport> BuildAsync(string name)
        {
            var report = await services.Builds.BuildAsync(root);
            await File.WriteAllTextAsync(Path.Combine(destination, name + ".log"), report.Log);
            if (!report.Success || !File.Exists(receipt))

            {
                throw new InvalidOperationException(report.Log);
            }
            return report;
        }
        var first = await BuildAsync("first");
        var buildDirectory = CubeMxBuildWorkspace.RequiresMirror(root)
            ? Directory.EnumerateDirectories(Path.Combine(data, "cubemx"), ".build", SearchOption.AllDirectories).Single()
            : FilePath(".build");
        if (!first.Artifacts.Contains(custom) || await File.ReadAllTextAsync(custom) != "CUSTOM_IMAGE")

        {
            throw new InvalidOperationException("Custom image not preserved.");
        }
        // 单独移除 include 预设中的变量，旧凭据应立即失效；复用原缓存会重新生成上一版映像。
        await File.WriteAllTextAsync(preset, defaults.Replace("\"GENERATE_PIN\":\"ON\"", "", StringComparison.Ordinal));
        try
        {
            await BuildDetailsService.ReadAsync(root);
            throw new InvalidOperationException("Receipt ignored a change to an included preset.");
        }
        catch (StudioXException ex) when (ex.Code == "BUILD_HISTORY_STALE")
        {
        }
        var configured = await services.Builds.ConfigureAsync(root);
        if (!configured.Success || File.Exists(receipt) ||
            (await File.ReadAllTextAsync(Path.Combine(buildDirectory, "CMakeCache.txt"))).Contains("GENERATE_PIN:", StringComparison.Ordinal))

        {
            throw new InvalidOperationException("Removed preset variable survived reconfiguration. " + configured.Log);
        }
        var regenerated = await BuildAsync("regenerated");
        if (regenerated.Artifacts.Contains(custom) || !regenerated.Artifacts.Contains(FilePath(".build/studiox-artifacts/app.bin")) ||
            await File.ReadAllTextAsync(custom) != "CUSTOM_IMAGE")

        {
            throw new InvalidOperationException("Stale custom image reused or overwritten.");
        }
        await File.WriteAllTextAsync(FilePath("Regenerated.ioc"), ioc.Replace("STM32F103C8T6", "STM32F407ZGT6", StringComparison.Ordinal));
        try
        {
            await services.Builds.ConfigureAsync(root);
            throw new InvalidOperationException("Configured a different device without reimport.");
        }
        catch (StudioXException ex) when (ex.Code == "CUBEMX_CHANGED")
        {
        }
        if (File.Exists(receipt))

        {
            throw new InvalidOperationException("Device changed but the previous receipt survived.");
        }
        await File.WriteAllTextAsync(FilePath("Regenerated.ioc"), ioc + "Mcu.Pin0=PA1\n");
        foreach (var macro in new[] { "STM32F407xx", "STM32F103xE", "STM32H7A3xxQ", "STM32G431xx" })
        {
            await File.WriteAllTextAsync(generated, drivers.Replace("STM32F103xB", macro, StringComparison.Ordinal));
            try
            {
                await services.Builds.BuildAsync(root);
                throw new InvalidOperationException("Wrong CMSIS target accepted: " + macro);
            }
            catch (StudioXException ex) when (ex.Code == "CUBEMX_TARGET_MISMATCH" && !File.Exists(receipt))
            {
            }
        }
        await File.WriteAllTextAsync(generated, drivers + "\ntarget_compile_options(app PRIVATE -mcpu=cortex-m3 -mcpu=cortex-m4)\n");
        try
        {
            await services.Builds.BuildAsync(root);
            throw new InvalidOperationException("Conflicting CPU override accepted.");
        }
        catch (StudioXException ex) when (ex.Code == "CUBEMX_TARGET_MISMATCH" && !File.Exists(receipt))
        {
        }
        await File.WriteAllTextAsync(generated, drivers.Replace("PIN=1", "PIN=2", StringComparison.Ordinal));
        // CubeMX 从库中复制的驱动可能保留旧日期。--fresh 只会删除顶层 CMakeFiles。
        await File.WriteAllTextAsync(driver, "int hardware(void) { return 2; }\n");
        File.SetLastWriteTimeUtc(driver, timestamp);
        var updated = await BuildAsync("pins");
        if (!updated.Log.Contains("重建 CMake 缓存", StringComparison.Ordinal) ||
            !updated.Log.Contains("driver.c.obj", StringComparison.Ordinal) ||
            !(await File.ReadAllTextAsync(FilePath(".build/compile_commands.json"))).Contains("-DPIN=2", StringComparison.Ordinal))

        {
            throw new InvalidOperationException("Regenerated definitions or HAL objects missing. " + updated.Log);
        }
        await File.AppendAllTextAsync(FilePath("main.c"), "/* user code */\n");
        var edited = await BuildAsync("edited");
        var repeated = await BuildAsync("incremental");
        if (edited.Log.Contains("重建 CMake 缓存", StringComparison.Ordinal) ||
            !repeated.Log.Contains("ninja: no work to do", StringComparison.Ordinal) || repeated.Artifacts.Contains(custom))

        {
            throw new InvalidOperationException("Incremental rebuild lost configuration or revived an old image.");
        }
        var changed = await services.Builds.BuildAsync(root, new InlineProgress(phase =>
        {
            if (phase == "编译固件")

            {
                File.AppendAllText(generated, "# regenerated while building\n");
            }
        }));
        if (changed.Success || File.Exists(receipt) || File.Exists(Path.Combine(buildDirectory, "studiox-runtime.json")) ||
            !changed.Log.Contains("工程输入发生变化", StringComparison.Ordinal))

        {
            throw new InvalidOperationException("Build raced with code generation. " + changed.Log);
        }
        await BuildAsync("recovery");
        await File.WriteAllTextAsync(FilePath("CMakeLists.txt"), cmake.Replace("app main.c", "app EXCLUDE_FROM_ALL main.c", StringComparison.Ordinal));
        try
        {
            await services.Builds.BuildAsync(root);
            throw new InvalidOperationException("Stale excluded target accepted.");
        }
        catch (StudioXException ex) when (ex.Code == "BUILD_ARTIFACT")
        {
        }
        if (File.Exists(receipt) || project != await ProjectService.ReadAsync(root) ||
            await File.ReadAllTextAsync(FilePath("main.c")) != source + "/* user code */\n")

        {
            throw new InvalidOperationException("Stale receipt or modified project.");
        }
        const string result = "PASS: removed included preset variable, fresh cache, stale image exclusion, device and CMSIS mismatches, regenerated pin definitions, preserved-date HAL object, incremental C edits, concurrent regeneration, recovery and excluded target.";
        await File.WriteAllTextAsync(Path.Combine(destination, "result.txt"), result);
        Console.WriteLine(result);
        return 0;
    }
}
