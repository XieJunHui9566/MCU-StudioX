using System.Buffers.Binary;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

internal static class FlashLayoutChecks
{
    private const uint Flash = 0x08000000;
    private const uint G4Bank2 = 0x08040000;
    private sealed record Segment(uint Physical, int Bytes = 4, uint? Virtual = null);

    public static async Task<int> RunAsync(string runtime, string directory)
    {
        var root = Path.GetFullPath(directory);
        if (Directory.Exists(root))

        {
            throw new InvalidOperationException("Use a new flash layout validation directory.");
        }
        Directory.CreateDirectory(root);

        // 两个 512 KiB 窗口之间有 512 KiB 空洞。按物理地址计数，不能按文件跨度或 RAM 运行地址计数。
        var split = Configuration("STM32H743ZGT6");
        Accept(split, true, new(Flash, 512 * 1024), new(0x08100000, 512 * 1024));
        Accept(split, true, new(Flash), new(0x0817fffc, 4, 0x24000000), new(0x24000004, 0));
        Reject(split, new(Flash), new(0x08080000, 4, 0x24000000));
        Reject(split, new(Flash), new(0x0807fffc, 8));
        Reject(split, new(Flash), new(0x080ffffc, 8));
        Reject(split, new(Flash), new(0x0817fffc, 8));
        Reject(split, new(Flash), new(0xfffffffc, 8));
        RejectBin(split, 512 * 1024 + 1);

        var full = Configuration("STM32H743ZIT6");
        Accept(full, false, new(Flash), new(0x0807fffc, 8), new(0x080ffffc, 8), new(0x081ffffc));
        Reject(full, new(Flash), new(0x081ffffc, 8));
        var f1 = Configuration("STM32F103C8T6");
        Accept(f1, false, new(Flash), new(0x0800fffc));
        Reject(f1, new(Flash), new(0x08010000));
        Reject(f1, new(Flash), new(Flash + 2));
        RejectBin(f1, 65537);
        Accept(Configuration("STM32G474RET6"), false, new(Flash), new(G4Bank2 - 4, 8), new(0x0807fffc));

        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"));
        var tools = await catalog.ResolveAsync(CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId);
        var downloads = new OpenOcdService(catalog);
        foreach (var (part, kib) in new[] { ("STM32G474CBT6", 128), ("STM32G474RCT6", 256) })
        {
            var config = Configuration(part);
            var half = (uint)kib * 512;
            // 一个段只能用连续布局，另一个只能用分银行布局。两种顺序均应拒绝。
            Reject(config, new(Flash), new(Flash + half), new(G4Bank2));
            Reject(config, new(Flash), new(G4Bank2), new(Flash + half));
            Reject(config, new(Flash), new(Flash + 2 * half - 4, 8));
            Reject(config, new(Flash), new(G4Bank2 - 4, 8));
            Reject(config, new(Flash), new(G4Bank2 + half - 4, 8));
            if (kib == 128)

            {
                Reject(config, new(Flash), new(0x08030000));
            }
            await CheckBindingAsync(null, new(Flash), new(Flash + half - 4));
            await CheckBindingAsync(false, new(Flash), new(Flash + half - 4, 8), new(Flash + 2 * half - 4));
            await CheckBindingAsync(true, new(Flash), new(G4Bank2, 4, 0x20000000), new(G4Bank2 + half - 4));

            async Task CheckBindingAsync(bool? expected, params Segment[] segments)
            {
                var elf = Accept(config, expected, segments);
                var bound = CubeMxDeviceCatalog.BindImage(config, expected);
                var script = bound.TargetScriptText ?? throw new InvalidOperationException("Missing target script");
                var project = Path.Combine(root, part + "-" + (expected?.ToString() ?? "shared"));
                var build = Directory.CreateDirectory(Path.Combine(project, ".build")).FullName;
                var manifest = Manifest(part);
                await JsonStore.WriteAsync(Path.Combine(project, ".studiox/project.json"), manifest);
                await JsonStore.WriteAsync(Path.Combine(project, ".studiox/toolchain.lock.json"),
                    new ToolchainLock(1, manifest.ToolsetId, manifest.ToolsetVersion, tools.Fingerprint));
                await File.WriteAllTextAsync(Path.Combine(project, "Layout.ioc"), $"Mcu.CPN={part}\nProjectManager.ProjectName=Layout\n");
                var image = Path.Combine(build, "layout.elf");
                await File.WriteAllBytesAsync(image, elf);
                await BuildReceipt.WriteAsync(project, manifest, tools.Fingerprint, [image], default,
                    await DebugSourceStamp.ComputeAsync(project, default));

                // 仅准备计划，确保下载及调试都采用与本次映像一致的 DBANK 限制。
                var download = await downloads.PrepareAsync(project, config.Options);
                var debug = await HardwareDebugPreparer.PrepareAsync(project, downloads);
                if (!download.Arguments.Contains(script) || debug.Configuration.TargetScriptText != script)

                {
                    throw new InvalidOperationException("Image layout lost during preparation: " + project);
                }

                // 工程下的同名文件不能替代随工具提供的目标脚本。
                Directory.CreateDirectory(Path.Combine(project, "target"));
                await File.WriteAllTextAsync(Path.Combine(project, "target/stm32g4x.cfg"), "error {unexpected project-local script}");
                // 仅在配置阶段执行身份检查，read_memory 返回固定模拟值。不得执行实际下载或调试计划。
                var parsed = await new ProcessRunner().RunAsync(new(tools.Tool("openocd"),
                    ["-c", "noinit; gdb port disabled; tcl port disabled; telnet port disabled",
                     "-s", tools.ResourceDirectory("openocdScripts"), "-f", "interface/cmsis-dap.cfg",
                     "-c", "transport select swd", "-c", script, "-c", Simulate(kib, expected)],
                    download.Configuration.OpenOcdWorkingDirectory(project), TimeSpan.FromSeconds(15), ToolsetEnvironment.Create(tools),
                    RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
                {
                    WriteDirectories = []
                });
                var log = parsed.StandardOutput + parsed.StandardError;
                await File.WriteAllTextAsync(Path.Combine(project, "layout.log"), log);
                if (!parsed.Success || !log.Contains("STUDIOX_LAYOUT_OK", StringComparison.Ordinal))

                {
                    throw new InvalidOperationException(project + " DBANK check failed: " + log);
                }
            }
        }
        const string result = "PASS: H743ZG split and H743ZI continuous, G474CB/RC shared or DBANK-specific layouts and G474RE continuous, F103C8 boundaries, ELF physical loads, BIN limits, download/debug plans and simulated DBANK guards. No hardware access.";
        await File.WriteAllTextAsync(Path.Combine(root, "result.txt"), result);
        Console.WriteLine(result);
        return 0;
    }

    private static ProjectManifest Manifest(string part) => new(1, "Layout", "", "", "", part, "",
        CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId,
        ProjectKind.CubeMx, new("Layout.ioc", "cmake/gcc-arm-none-eabi.cmake", null));

    private static DownloadConfiguration Configuration(string part) =>
        Stm32DownloadCatalog.Find(Manifest(part)) ?? throw new InvalidOperationException("Missing profile: " + part);

    private static byte[] Accept(DownloadConfiguration config, bool? expected, params Segment[] segments)
    {
        var elf = Elf(segments);
        var size = FirmwareImage.Validate(elf, "elf", config.Device, out var layout);
        if (layout != expected || size != (ulong)segments.Sum(segment => segment.Bytes))

        {
            throw new InvalidOperationException($"Unexpected {config.Device.Id} layout {layout}, load size {size}");
        }
        return elf;
    }

    private static void Reject(DownloadConfiguration config, params Segment[] segments) =>
        RejectImage(config, "elf", Elf(segments));

    private static void RejectBin(DownloadConfiguration config, int bytes) =>
        RejectImage(config, "bin", new byte[bytes]);

    private static void RejectImage(DownloadConfiguration config, string format, byte[] bytes)
    {
        try
        {
            FirmwareImage.Validate(bytes, format, config.Device, out _);
            throw new InvalidOperationException($"Expected {config.Device.Id} to reject invalid {format} layout.");
        }
        catch (StudioXException error) when (error.Code == "DOWNLOAD_IMAGE")
        {
        }
    }

    // 合成 32 位小端 ARM ELF。只写程序头和段载荷，入口为第一段的 Thumb 地址。
    private static byte[] Elf(Segment[] segments)
    {
        var payload = 52 + segments.Length * 32;
        var data = new byte[payload + segments.Sum(segment => segment.Bytes)];
        void U16(int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), value);
        void U32(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
        U32(0, 0x464c457f);
        data[4] = data[5] = data[6] = 1;
        U16(16, 2);
        U16(18, 40);
        U32(20, 1);
        U32(24, segments[0].Physical | 1);
        U32(28, 52);
        U16(40, 52);
        U16(42, 32);
        U16(44, (ushort)segments.Length);
        var row = 52;
        foreach (var segment in segments)
        {
            U32(row, 1);
            U32(row + 4, (uint)payload);
            U32(row + 8, segment.Virtual ?? segment.Physical);
            U32(row + 12, segment.Physical);
            U32(row + 16, (uint)segment.Bytes);
            U32(row + 20, (uint)Math.Max(4, segment.Bytes));
            U32(row + 24, 5);
            U32(row + 28, 4);
            payload += segment.Bytes;
            row += 32;
        }
        return data;
    }

    private static string Simulate(int kib, bool? expected) => $$$"""
        set expected {{{(expected.HasValue ? expected.Value ? 1 : 0 : -1)}}}
        proc read_memory {address width count} {
            global bank
            if {$count != 1} {error UNEXPECTED_READ}
            if {$address == 0xe000ed00 && $width == 32} {return [list 0x410fc241]}
            if {$address == 0xe0042000 && $width == 32} {return [list 0x20000469]}
            if {$address == 0x1fff75e0 && $width == 16} {return [list {{{kib}}}]}
            if {$address == 0x40022020 && $width == 32} {return [list [expr {0xaa | ($bank << 22)}]]}
            error UNEXPECTED_READ
        }
        foreach bank {0 1} {
            if {$expected < 0 || $expected == $bank} {
                studiox_check_target
            } elseif {![catch {studiox_check_target} reason] || ![string match "*DBANK=*" $reason]} {
                error "WRONG_BANK_GUARD expected=$expected got=$bank"
            }
        }
        echo STUDIOX_LAYOUT_OK
        shutdown
        """;
}
