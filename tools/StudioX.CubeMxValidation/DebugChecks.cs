using System.Security.Cryptography;
using System.Text.Json.Nodes;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

internal static class DebugChecks
{
    private sealed record Fixture(string Part, string Core, bool Fpu, string Define, int FlashKiB);

    private static readonly Fixture[] Fixtures =
    [
        new("STM32F103C8T6", "Cortex-M3", false, "STM32F103xB", 64),
        new("STM32F407ZGT6", "Cortex-M4", true, "STM32F407xx", 1024),
        new("STM32F030C8T6", "Cortex-M0", false, "STM32F030x8", 64),
        new("STM32G071RBT6", "Cortex-M0+", false, "STM32G071xx", 128),
        new("STM32F207ZGT6", "Cortex-M3", false, "STM32F207xx", 1024),
        new("STM32F303CCT6", "Cortex-M4", true, "STM32F303xC", 256),
        new("STM32G431CBT6", "Cortex-M4", true, "STM32G431xx", 128),
        new("STM32F767ZIT6", "Cortex-M7", true, "STM32F767xx", 2048),
        new("STM32L476RGT6", "Cortex-M4", true, "STM32L476xx", 1024),
        new("STM32H743ZIT6", "Cortex-M7", true, "STM32H743xx", 2048),
        new("STM32L552ZET6", "Cortex-M33", true, "STM32L552xx", 512),
        new("STM32U575ZIT6", "Cortex-M33", true, "STM32U575xx", 2048),
        // H7、L0 和 L1 分别提供单 bank 和双 bank 脚本。各取一个，避免一套脚本通过掩盖另一套缺失。
        new("STM32H723ZGT6", "Cortex-M7", true, "STM32H723xx", 1024),
        new("STM32L031K6T6", "Cortex-M0+", false, "STM32L031xx", 32),
        new("STM32L072CZT6", "Cortex-M0+", false, "STM32L072xx", 192),
        new("STM32L151CBT6", "Cortex-M3", false, "STM32L151xB", 128),
        new("STM32L152RET6", "Cortex-M3", false, "STM32L152xE", 512),
        new("STM32C031C6T6", "Cortex-M0+", false, "STM32C031xx", 32),
        new("STM32U083RCT6", "Cortex-M0+", false, "STM32U083xx", 256),
        new("STM32U375RGT6", "Cortex-M33", true, "STM32U375xx", 1024)
    ];

    public static async Task<int> RunAsync(string runtime, string directory, bool mcpOnly = false)
    {
        var root = Path.GetFullPath(directory);
        if (Directory.Exists(root))
        {
            throw new InvalidOperationException("Use a new debug validation directory.");
        }
        await using var services = new WorkbenchService(runtime, Path.Combine(root, "user-data"));
        if (mcpOnly)
        {
            await CheckAsync(services, root, Fixtures.Single(item => item.Part == "STM32L476RGT6"));
            return 0;
        }
        foreach (var fixture in Fixtures)
        {
            await CheckAsync(services, root, fixture);
        }
        var result = $"PASS: {string.Join(" / ", Fixtures.Select(item => item.Part))}, named ELF, Chinese paths with spaces, saved ST-Link + DAP selections, GDB source breakpoints and OpenOCD noinit, J-Link download only, reject mismatched CPU and stripped symbols, replaced ELF and changed .ioc. No hardware access.";
        await File.WriteAllTextAsync(Path.Combine(root, "result.txt"), result);
        Console.WriteLine(result);
        return 0;
    }

    private static async Task CheckAsync(WorkbenchService services, string root, Fixture fixture)
    {
        var (part, core, fpu, define, flashKiB) = fixture;
        var cpu = core == "Cortex-M0+" ? "cortex-m0plus" : core.ToLowerInvariant();
        var directory = Path.Combine(root, "中文 调试 " + part);
        string PathTo(string path) => Path.Combine(directory, path);
        Directory.CreateDirectory(PathTo("cmake/stm32cubemx"));
        Directory.CreateDirectory(PathTo("Core/Src"));
        await File.WriteAllTextAsync(PathTo("Board.ioc"), $"Mcu.CPN={part}\nProjectManager.ProjectName=Board\n");
        await File.WriteAllTextAsync(PathTo("cmake/gcc-arm-none-eabi.cmake"), $"""
            set(CMAKE_SYSTEM_NAME Generic)
            set(CMAKE_SYSTEM_PROCESSOR arm)
            set(CMAKE_C_COMPILER arm-none-eabi-gcc)
            set(CMAKE_TRY_COMPILE_TARGET_TYPE STATIC_LIBRARY)
            set(CMAKE_EXECUTABLE_SUFFIX_C .elf)
            set(CMAKE_C_FLAGS "-mcpu={cpu} -mthumb")
            """);
        await File.WriteAllTextAsync(PathTo("cmake/stm32cubemx/CMakeLists.txt"), $"""
            target_sources(board_app PRIVATE ../../Core/Src/main.c)
            target_compile_definitions(board_app PRIVATE {define})
            """);
        await File.WriteAllTextAsync(PathTo("CMakeLists.txt"), """
            cmake_minimum_required(VERSION 3.24)
            project(Board LANGUAGES C)
            add_executable(board_app)
            add_subdirectory(cmake/stm32cubemx)
            target_compile_options(board_app PRIVATE -g2)
            target_link_options(board_app PRIVATE -nostdlib -Wl,-e,main "-T${CMAKE_CURRENT_SOURCE_DIR}/board.ld")
            """);
        var project = await services.CubeMx.ImportAsync(directory);
        Check(project.DeviceId == part && ProjectCapabilities.For(project).Debug, part + " import");
        var config = await services.Downloads.ConfigurationAsync(directory) ?? throw new InvalidOperationException("No configuration for " + part);
        var target = OpenOcdDebugPlanner.ResolveTarget(config);
        Check(config.Device.Id == part && target.Core == core && target.HasFpu == fpu &&
              config.Device.CpuFlags.Contains("-mcpu=" + cpu) && config.Device.FlashBytes == flashKiB * 1024 &&
              target.SupportsScbFaultCapture == (core is "Cortex-M3" or "Cortex-M4" or "Cortex-M7"), "Wrong target " + part);
        Check(Stm32DebugTarget.Find(config.Device with { CpuFlags = ["-mcpu=cortex-m23"] }) is null &&
              Stm32DebugTarget.Find(config.Device with { RamBytes = config.Device.RamBytes + 1024 }) is null &&
              Stm32DebugTarget.Find(config.Device with { FlashBytes = config.Device.FlashBytes / 2 }) is null, "Accepted mismatched layout or CPU for " + part);
        if (core == "Cortex-M4" && fpu)
        {
            Check(Stm32DebugTarget.Find(config.Device with
            {
                CpuFlags = ["-mcpu=cortex-m4+nofp", "-mthumb", "-mfloat-abi=soft"]
            })?.HasFpu == true,
                "Soft-float build changed hardware FPU capability for " + part);
        }
        // 包括不同 SRAM 起始地址的 F7/H7。M33 用普通非安全映像，不打开安全扩展。
        await File.WriteAllTextAsync(PathTo("board.ld"), $$"""
            SECTIONS {
                .text 0x08000000 : { *(.text*) }
                .data 0x{{config.Device.RamOrigin:x8}} : AT(0x08001000) { *(.data*) }
            }
            """);
        await File.WriteAllTextAsync(PathTo("Core/Src/main.c"), """
            volatile int counter = 2;
            int main(void)
            {
                while (1) { counter++; }
            }
            """);
        var build = await services.Builds.BuildAsync(directory);
        Check(build.Success, build.Log);
        var preview = await services.Downloads.PreviewAsync(directory, config.Options);
        Check(preview.Format == "elf" && Path.GetFileName(preview.SourceImage) == "board_app.elf", "Missing original ELF");
        foreach (var probe in new[] { "stlink", "cmsis-dap", "jlink" })
        {
            // 模拟界面切换探针。调试准备必须重新读取下载设置，不能只替换传给规划器的内存对象。
            var options = new DownloadOptions(probe, 2000, probe == "jlink" ? null : "offline-" + probe);
            await services.Downloads.SaveOptionsAsync(directory, options);
            var download = await services.Downloads.PrepareAsync(directory, options);
            Check(download.Configuration.Options == options &&
                  download.Arguments.Any(arg => arg.EndsWith(probe + ".cfg", StringComparison.Ordinal)), "Wrong download probe " + probe);
            if (probe == "stlink")
            {
                OpenOcdImageChecks.CheckDownloadPolicy(download);
                if (part == "STM32F103C8T6")

                {
                    SwdPlanChecks.CheckCatalog(directory, project, download.Tools);
                }
            }
            if (probe == "jlink")
            {
                await RejectAsync("DEBUG_PROBE", () => HardwareDebugPreparer.PrepareAsync(directory, services.Downloads));
                await services.Downloads.SaveOptionsAsync(directory, config.Options);
                continue;
            }
            var prepared = await HardwareDebugPreparer.PrepareAsync(directory, services.Downloads);
            Check(prepared.BuildGuard is not null && prepared.BuildGuard == download.BuildGuard, "Missing CubeMX build guard");
            using (await prepared.BuildGuard!.AcquireAsync(directory, prepared.Elf, null, default))
            {
            }
            Check(prepared.Configuration.Options == options, "Wrong saved debug probe " + probe);
            if (part == "STM32L476RGT6" && probe == "stlink")

            {
                await SwdPlanChecks.CheckApprovalsAsync(services, prepared);
            }
            Check(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(prepared.Elf))) == preview.Sha256, "Debug ELF differs from download");
            await CheckLocalSymbolsAsync(prepared, 4);
            var plan = OpenOcdDebugPlanner.Create(directory, prepared.Configuration, prepared.Tools, prepared.Elf, tclPort: 46666);
            var identify = Array.FindIndex(plan.AttachCommands, command => command.Contains("monitor studiox_check_target", StringComparison.Ordinal));
            var verify = Array.FindIndex(plan.AttachCommands, command => command.Contains("monitor verify_image", StringComparison.Ordinal));
            Check(plan.OpenOcdArguments.Contains("gdb flash_program disable") &&
                  plan.OpenOcdArguments.Any(arg => arg.EndsWith(probe + ".cfg", StringComparison.Ordinal)) &&
                  plan.OpenOcdArguments.Any(arg => arg.StartsWith("adapter serial ", StringComparison.Ordinal) && arg.Contains(options.Serial!, StringComparison.Ordinal)) &&
                  download.Arguments.Any(arg => arg.StartsWith("adapter serial ", StringComparison.Ordinal) && arg.Contains(options.Serial!, StringComparison.Ordinal)) &&
                  identify >= 0 && verify > identify &&
                  !plan.InitializeCommands.Any(command => command.Contains("target-download", StringComparison.Ordinal)), "Unsafe debug plan " + probe);
            // 仅解析默认附加配置，禁用自动 init，在配置阶段退出。下载命令及复位连接参数不能传给进程。
            Check(!plan.OpenOcdArguments.Any(arg => arg.StartsWith("init", StringComparison.Ordinal)), "Unexpected explicit init");
            var parsed = await new ProcessRunner().RunAsync(new(plan.OpenOcd,
                ["-c", "noinit", .. plan.OpenOcdArguments, "-c",
                 "if {$studiox_plot_target ne [target current]} { error WRONG_DEBUG_CORE }; echo STUDIOX_OFFLINE_OK; shutdown"],
                directory, TimeSpan.FromSeconds(15), ToolsetEnvironment.Create(prepared.Tools),
                RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
            {
                WriteDirectories = []
            });
            var log = parsed.StandardOutput + parsed.StandardError;
            await File.WriteAllTextAsync(Path.Combine(root, part + "-" + probe + ".log"), log);
            Check(parsed.Success && log.Contains("STUDIOX_OFFLINE_OK", StringComparison.Ordinal), log);
        }
        if (part == "STM32F103C8T6")
        {
            var receiptPath = PathTo(".build/studiox-build-receipt.json");
            var receiptText = await File.ReadAllTextAsync(receiptPath);
            var receipt = JsonNode.Parse(receiptText)!;
            File.Copy(preview.SourceImage, PathTo(".build/alternate.elf"));
            receipt["images"]![0]!["symbolsPath"] = ".build/alternate.elf";
            await File.WriteAllTextAsync(receiptPath, receipt.ToJsonString());
            await RejectAsync("DEBUG_SYMBOLS", () => HardwareDebugPreparer.PrepareAsync(directory, services.Downloads));
            await File.WriteAllTextAsync(receiptPath, receiptText);
            await File.AppendAllTextAsync(PathTo("CMakeLists.txt"), "\ntarget_link_options(board_app PRIVATE -Wl,--strip-debug)\n");
            var stripped = await services.Builds.BuildAsync(directory);
            Check(stripped.Success, stripped.Log);
            var noSymbols = await HardwareDebugPreparer.PrepareAsync(directory, services.Downloads);
            await RejectAsync("DEBUG_SYMBOLS", async () =>
            {
                await using var local = await GdbProcessTransport.StartLocalAsync(noSymbols);
            });
        }
        else if (part == "STM32F407ZGT6")
        {
            var original = await File.ReadAllBytesAsync(preview.SourceImage);
            await File.AppendAllTextAsync(preview.SourceImage, "unexpected");
            await RejectAsync("DOWNLOAD_CHANGED", () => HardwareDebugPreparer.PrepareAsync(directory, services.Downloads));
            await File.WriteAllBytesAsync(preview.SourceImage, original);
            await File.WriteAllTextAsync(PathTo("Board.ioc"), "Mcu.CPN=STM32F103C8T6\nProjectManager.ProjectName=Board\n");
            await RejectAsync("DEBUG_TARGET", () => HardwareDebugPreparer.PrepareAsync(directory, services.Downloads));
            // F401CC 的 Ux 和 Yx 均为有效封装，不能在一个工程中混用。
            const string order = "Mcu.CPN=STM32F401CCU6\n";
            await File.WriteAllTextAsync(PathTo("Board.ioc"), order + "Mcu.Name=STM32F401C(B-C)Ux");
            Check((await services.CubeMx.InspectAsync(directory)).TargetId == "STM32F401CC", "Lost F401 Ux package");
            await File.WriteAllTextAsync(PathTo("Board.ioc"), order + "Mcu.Name=STM32F401C(B-C)Yx");
            await RejectAsync("CUBEMX_IDENTITY", () => services.CubeMx.InspectAsync(directory));
        }
        else if (part == "STM32H743ZIT6")
        {
            // 二次生成后仍为 H7、M7，但器件与 Flash 布局已不同，不能复用旧下载凭据。
            await File.WriteAllTextAsync(PathTo("Board.ioc"), "Mcu.CPN=STM32H723ZGT6\nProjectManager.ProjectName=Board\n");
            await RejectAsync("DOWNLOAD_UNSUPPORTED", () => services.Downloads.PrepareAsync(directory, config.Options));
            await RejectAsync("DEBUG_TARGET", () => HardwareDebugPreparer.PrepareAsync(directory, services.Downloads));
        }
        else if (part == "STM32C031C6T6")
        {
            // 短型号确定容量，但不能把目录中排在前面的 Tx 当成封装依据。
            const string model = "Mcu.CPN=STM32C031C6\n";
            const string selector = "Mcu.Name=STM32C031C(4-6)Ux\n";
            await File.WriteAllTextAsync(PathTo("Board.ioc"), model + selector);
            Check((await services.CubeMx.InspectAsync(directory)).FlashKiB == 32, "Lost C031 Ux selector");
            const string package = model + "Mcu.UserName=STM32C031C6Ux\n";
            await File.WriteAllTextAsync(PathTo("Board.ioc"), package + selector);
            Check((await services.CubeMx.InspectAsync(directory)).FlashKiB == 32, "Lost C031 Ux package");
            foreach (var conflict in new[] { "Mcu.Name=STM32C031C(4-6)Tx", "ProjectManager.DeviceId=STM32C031C6Tx", "ProjectManager.DeviceId=STM32C031C4Ux" })
            {
                await File.WriteAllTextAsync(PathTo("Board.ioc"), package + conflict);
                await RejectAsync("CUBEMX_IDENTITY", () => services.CubeMx.InspectAsync(directory));
            }
        }
        Console.WriteLine($"PASS {part} / {core} / board_app.elf");
    }

    internal static async Task CheckLocalSymbolsAsync(HardwareDebugPreparation prepared, int line)
    {
        // 只在 GDB 本地加载符号。用相对路径设置断点，核实返回的绝对路径指向用户工程。
        const string relative = "Core/Src/main.c";
        var expected = Path.GetFullPath(relative, prepared.ProjectDirectory);
        bool IsMain(string file) => Path.IsPathFullyQualified(file) && Path.GetFullPath(file).Equals(expected, StringComparison.OrdinalIgnoreCase);
        if (prepared.ProjectDirectory.Any(c => !char.IsAscii(c)))
        {
            var plan = OpenOcdDebugPlanner.Create(prepared.ProjectDirectory, prepared.Configuration, prepared.Tools, prepared.Elf);
            Check(plan.SymbolCommands.Contains("-file-exec-and-symbols \"debug.elf\"") &&
                plan.AttachCommands.Contains("-interpreter-exec console " + MiRecord.Quote("monitor verify_image \"debug.elf\" 0 elf")),
                "GDB and OpenOCD must share the staged ELF.");
        }
        await using var local = await GdbProcessTransport.StartLocalAsync(prepared);
        var sources = await local.Adapter.SendAsync("-file-list-exec-source-files");
        Check(sources.Get("files")?.Values.Any(file => IsMain(file.String("fullname"))) == true, "GDB missing " + expected);
        var lines = await local.Adapter.SendAsync("-symbol-list-lines main.c");
        Check(lines.Get("lines")?.Values.Any(entry => int.TryParse(entry.String("line"), out var number) && number == line) == true,
            $"GDB missing executable line {expected}:{line}");
        var binding = await local.Adapter.SendAsync("-break-insert -f " + MiRecord.Quote($"{relative}:{line}"));
        var point = binding.Get("bkpt");
        Check(point is not null && point.String("addr") != "<PENDING>" && IsMain(point.String("fullname")) &&
            int.TryParse(point.String("line"), out var bound) && bound == line, $"GDB failed to bind {expected}:{line}");
    }

    private static async Task RejectAsync(string code, Func<Task> action)
    {
        try
        {
            await action();
            throw new InvalidOperationException("Expected " + code);
        }
        catch (StudioXException error) when (error.Code == code)
        {
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
