using System.Text.RegularExpressions;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

internal static class RtosTemplateChecks
{
    internal static async Task RunAsync(string toolsets, string directory, string archives)
    {
        var output = Path.GetFullPath(directory);
        if (Directory.Exists(output))
        {
            throw new IOException("Use a new validation directory.");
        }
        Directory.CreateDirectory(output);
        var repository = new PackRepository(Path.Combine(output, "packs"));
        var catalog = new ToolsetCatalog(Path.GetFullPath(toolsets));
        var compiler = await catalog.ResolveAsync("agm.agrv", "1.0.0", "agrv-gcc-11.1.0");
        var runner = new ProcessRunner();
        var checks = new List<string>();
        void Check(bool success, string text)
        {
            if (!success)
            {
                throw new InvalidOperationException(text);
            }
            checks.Add(text);
            Console.WriteLine("PASS " + text);
        }
        var tested = new HashSet<string>();
        foreach (var archive in Directory.GetFiles(Path.GetFullPath(archives), "*.mcupack").OrderByDescending(path => Path.GetFileName(path)))
        {
            var pack = await repository.ImportAsync(archive);
            var templateRoot = Path.Combine(pack.RootDirectory, "templates/freertos");
            Check(Directory.EnumerateFiles(templateRoot, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(templateRoot, file)).ToHashSet().SetEquals(["FreeRTOSConfig.h", "main.c"]),
                pack.Manifest.Id + " ships only FreeRTOS configuration and entry");
            foreach (var device in pack.Manifest.Devices.OrderBy(item => item.Id))
            {
                Check(tested.Add(device.Id) && device.Templates.Single(item => item.Id == "freertos-mcu").Ag32Sources is null,
                    device.Id + " has no special-mode example overrides");
                foreach (var mixed in new[] { false, true })
                {
                    var template = mixed ? "freertos-mcu-with-logic" : "freertos-mcu";
                    var root = Path.Combine(output, "中文工程 with spaces", device.Id + "-" + template);
                    Check(device.Templates.Count(item => item.Id.StartsWith("freertos-", StringComparison.Ordinal)) == 1,
                        device.Id + " provides one FreeRTOS template");
                    var project = await new ProjectService().CreateAsync(pack, device.Id, "freertos-mcu", "rtos_demo", root, enableAg32Logic: mixed);
                    Check((project.Logic is not null) == mixed && project.PinMapping is not null,
                        device.Id + " " + template + " special mode follows the creation checkbox only");
                    var source = await File.ReadAllTextAsync(Path.Combine(root, "src/main.c"));
                    var cmake = await File.ReadAllTextAsync(Path.Combine(root, "device/CMakeLists.txt"));
                    var ve = await File.ReadAllTextAsync(Path.Combine(root, "logic/pins.ve"));
                    var top = Path.Combine(root, "logic/user_logic.v");
                    var system = await File.ReadAllTextAsync(Path.Combine(root, Ag32SystemSupport.SourcePath));
                    Check(source.Contains("vTaskStartScheduler();") && source.Contains("configASSERT(0)") &&
                        !Regex.IsMatch(source, @"xTaskCreate|app_|GPIO|vTaskDelay|HeartbeatTask|WorkerTask") &&
                        cmake.Contains("STUDIOX_FREERTOS=1") && !cmake.Contains("STUDIOX_AG32_LOGIC_LOOPBACK") &&
                        !system.Contains("STUDIOX_AG32_LOGIC_LOOPBACK") && !system.Contains("@@") &&
                        File.Exists(Path.Combine(root, "include/FreeRTOSConfig.h")),
                        device.Id + " " + template + " starts scheduler without example tasks or GPIO initialization");
                    Check(ve.Split('\n').Select(line => line.Trim()).Where(line => line.Length != 0)
                        .SequenceEqual(["HSECLK 8", "SYSCLK 200", "BUSCLK 100"]) && File.Exists(top) == mixed &&
                        (!mixed || Regex.IsMatch(await File.ReadAllTextAsync(top), @"module user_logic\s*\(\s*input wire sys_clock,\s*input wire bus_clock,\s*input wire resetn,\s*input wire stop\s*\);\s*(?://[^\r\n]*)?\s*endmodule\s*\z")),
                        device.Id + " " + template + " no preassigned IP, pins, ports or logic");
                    var build = new BuildService(catalog);
                    if (!mixed || device.Id == "AG32VF303CCT6")
                    {
                        var first = await build.BuildAsync(root);
                        await File.WriteAllTextAsync(Path.Combine(root, "joint-build.log"), first.Log);
                        Check(first.Success && (mixed ? first.Log.Contains("片内逻辑时序") : first.Log.Contains("仅编译 MCU 固件")),
                            device.Id + " " + template + " unmodified first build");
                        await build.RequireCurrentArtifactsAsync(root, project, first);
                        if (!mixed)
                        {
                            try
                            {
                                await new Ag32PinMappingBuildService(catalog).RequireImageAsync(root);
                                throw new InvalidOperationException("Empty mapping incorrectly available for download");
                            }
                            catch (StudioXException e) when (e.Code == "AG32_MAPPING_BUILD_REQUIRED")
                            {
                                Check(true, device.Id + " no download receipt for empty mapping");
                            }
                        }
                    }
                    else
                    {
                        var configured = await build.ConfigureAsync(root);
                        Check(configured.Success, device.Id + " " + template + " configures with generated system support");
                        var result = await runner.RunAsync(new(compiler.Tool("ninja"), ["-C", ".build"], root,
                            TimeSpan.FromMinutes(3), ToolsetEnvironment.Create(compiler), RemoveEnvironment: ToolsetEnvironment.AmbientVariables));
                        await File.WriteAllTextAsync(Path.Combine(root, "compile.log"), result.StandardOutput + result.StandardError);
                        Check(result.Success && !Regex.IsMatch(result.StandardOutput + result.StandardError, @"(?i)warning:"),
                            device.Id + " " + template + " real GCC and linker succeed without warnings");
                    }
                    var map = await File.ReadAllTextAsync(Path.Combine(root, ".build/firmware.map"));
                    Check(map.Contains("vTaskStartScheduler") && map.Contains("portASM.S.obj") && map.Contains("heap_4.c.obj") && map.Contains("StudioX_FreeRtosInterruptHandler") &&
                        map.Contains("vPortSetupTimerInterrupt") && map.Contains("StudioX_BeforeMain"),
                        device.Id + " " + template + " links scheduler, heap, timer and system constructor");
                    Check(Regex.IsMatch(map, @"\.text\.trap_entry\s+0x[0-9a-f]+\s+0x[0-9a-f]+[^\r\n]+portASM\.S\.obj") &&
                        Regex.IsMatch(map, @"\.text\.vPortSetupTimerInterrupt\s+0x0*800[0-9a-f]+\s+0x[0-9a-f]+[^\r\n]+StudioX_System\.c\.obj"),
                        device.Id + " " + template + " resolves the RTOS trap and actual-clock timer instead of weak fallbacks");
                    Check(File.Exists(Path.Combine(root, "device/vendor/licenses/FreeRTOS-LICENSE.md")),
                        device.Id + " " + template + " keeps the FreeRTOS license in generated projects");
                    if (device.Id == "AG32VF303CCT6")
                    {
                        var assembly = await runner.RunAsync(new(compiler.Tool("objdump"), ["-d", "-M", "numeric", ".build/firmware.elf"], root,
                            TimeSpan.FromMinutes(1), ToolsetEnvironment.Create(compiler), RemoveEnvironment: ToolsetEnvironment.AmbientVariables));
                        await File.WriteAllTextAsync(Path.Combine(root, "firmware-disassembly.txt"), assembly.StandardOutput + assembly.StandardError);
                        Check(assembly.Success && assembly.StandardOutput.Contains("fsw\tf0,4(x2)") &&
                            assembly.StandardOutput.Contains("flw\tf0,4(x2)") && assembly.StandardOutput.Contains("frcsr") &&
                            assembly.StandardOutput.Contains("fscsr"), template + " compiled trap preserves f0 outside mepc and saves floating control state");
                    }
                }
            }
        }
        Check(tested.Count == 7, "all seven AG32 devices tested in both modes");
        await JsonStore.WriteAsync(Path.Combine(output, "result.json"), new
        {
            success = true,
            checks,
            hardwareAccessed = false
        });
    }
}
