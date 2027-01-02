using StudioX.Engine;
using StudioX.Foundation;

internal static class GuardChecks
{
    private sealed record Fixture(string Part, int Cpu, int Die, uint IdAddress, uint SizeAddress, int KiB);

    // 预期值来自 ST 器件资料和随附 OpenOCD 驱动，不能从受测目录或生成的 Tcl 反推。
    private static readonly Fixture[] Fixtures =
    [
        new("STM32C031C6T6",  0xC60, 0x453, 0x40015800, 0x1FFF75A0, 32),
        new("STM32F030C8T6",  0xC20, 0x440, 0x40015800, 0x1FFFF7CC, 64),
        new("STM32F207ZGT6",  0xC23, 0x411, 0xE0042000, 0x1FFF7A22, 1024),
        new("STM32F303CCT6",  0xC24, 0x422, 0xE0042000, 0x1FFFF7CC, 256),
        new("STM32F722RCT6",  0xC27, 0x452, 0xE0042000, 0x1FF07A22, 256),
        new("STM32F767ZIT6",  0xC27, 0x451, 0xE0042000, 0x1FF0F442, 2048),
        new("STM32G071RBT6",  0xC60, 0x460, 0x40015800, 0x1FFF75E0, 128),
        new("STM32G431CBT6",  0xC24, 0x468, 0xE0042000, 0x1FFF75E0, 128),
        new("STM32G474RBT6",  0xC24, 0x469, 0xE0042000, 0x1FFF75E0, 128),
        new("STM32G474RCT6",  0xC24, 0x469, 0xE0042000, 0x1FFF75E0, 256),
        new("STM32G474RET6",  0xC24, 0x469, 0xE0042000, 0x1FFF75E0, 512),
        new("STM32H723ZGT6",  0xC27, 0x483, 0x5C001000, 0x1FF1E880, 1024),
        new("STM32H743ZIT6",  0xC27, 0x450, 0x5C001000, 0x1FF1E880, 2048),
        new("STM32H7A3ZIT6",  0xC27, 0x480, 0x5C001000, 0x08FFF80C, 2048),
        new("STM32L031K6T6",  0xC60, 0x425, 0x40015800, 0x1FF8007C, 32),
        new("STM32L072CZT6",  0xC60, 0x447, 0x40015800, 0x1FF8007C, 192),
        new("STM32L151CBT6",  0xC23, 0x416, 0xE0042000, 0x1FF8004C, 128),
        new("STM32L151CBT6A", 0xC23, 0x429, 0xE0042000, 0x1FF8004C, 128),
        new("STM32L151RCT6",  0xC23, 0x427, 0xE0042000, 0x1FF800CC, 256),
        new("STM32L151RCT6A", 0xC23, 0x436, 0xE0042000, 0x1FF800CC, 256),
        new("STM32L151RDT6",  0xC23, 0x436, 0xE0042000, 0x1FF800CC, 384),
        new("STM32L152RET6",  0xC23, 0x437, 0xE0042000, 0x1FF800CC, 512),
        new("STM32L476RGT6",  0xC24, 0x415, 0xE0042000, 0x1FFF75E0, 1024),
        new("STM32L552ZET6",  0xD21, 0x472, 0xE0044000, 0x0BFA05E0, 512),
        new("STM32U031K6U6",  0xC60, 0x459, 0x40015800, 0x1FFF3EA0, 32),
        new("STM32U083RCT6",  0xC60, 0x489, 0x40015800, 0x1FFF6EA0, 256),
        new("STM32U375RGT6",  0xD21, 0x454, 0xE0044000, 0x0BFA07A0, 1024),
        new("STM32U575ZIT6",  0xD21, 0x482, 0xE0044000, 0x0BFA07A0, 2048)
    ];

    public static async Task<int> RunAsync(string runtime, string directory)
    {
        var root = Path.GetFullPath(directory);
        if (Directory.Exists(root))

        {
            throw new InvalidOperationException("Use a new guard validation directory.");
        }
        Directory.CreateDirectory(root);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"));
        var tools = await catalog.ResolveAsync(CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion,
            CubeMxImportService.CompilerId, CancellationToken.None);
        var downloads = new OpenOcdService(catalog);
        var runner = new ProcessRunner();
        var environment = ToolsetEnvironment.Create(tools);
        var passes = 0;
        var rejections = 0;
        foreach (var fixture in Fixtures)
        {
            var project = Path.Combine(root, fixture.Part);
            var manifest = new ProjectManifest(1, "Guard", "", "", "", fixture.Part, "",
                CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId,
                ProjectKind.CubeMx, new("Guard.ioc", "cmake/gcc-arm-none-eabi.cmake", null));
            await JsonStore.WriteAsync(Path.Combine(project, ".studiox/project.json"), manifest);
            await File.WriteAllTextAsync(Path.Combine(project, "Guard.ioc"), $"Mcu.CPN={fixture.Part}\nProjectManager.ProjectName=Guard\n");
            var config = await downloads.ConfigurationAsync(project);
            if (config?.TargetScriptText is not { } script || config.Device.FlashBytes != fixture.KiB * 1024)

            {
                throw new InvalidOperationException("Missing or incorrect CubeMX profile for " + fixture.Part);
            }

            foreach (var adapter in new[] { "cmsis-dap", "stlink", "stlink-hla" })
            {
                var options = new DownloadOptions(adapter == "cmsis-dap" ? adapter : "stlink", 2000)
                {
                    UseStLinkHla = adapter == "stlink-hla"
                };
                var plan = OpenOcdService.CreateArguments(project, config, options, tools, "guard.elf", "elf");
                var prepare = fixture.Die is 0x454 or 0x472 ? "studiox_prepare_flash; " : "";
                if (!plan.Contains(Path.Combine(tools.ResourceDirectory("openocdScripts"), "interface", adapter + ".cfg")) ||
                    !plan.Contains(script) || !plan[^1].Contains($"studiox_check_target; {prepare}echo [flash write_image erase", StringComparison.Ordinal))

                {
                    throw new InvalidOperationException($"{fixture.Part} incorrect {adapter} plan: {plan[^1]}");
                }

                // 绝不执行下载计划。只加载接口、目标定义和模拟寄存器，关闭初始化与监听端口。
                await CheckScriptAsync(project, fixture, adapter, script);
                passes++;
            }
        }
        var summary = $"PASS: {Fixtures.Length} CubeMX profiles, {passes} CMSIS-DAP/ST-Link/HLA plans, {rejections} rejected mismatches and read failures. CPU selection, reset events, register addresses and widths, CPUID, DEV_ID, Flash size, L1 encoding, G4 DBANK, M33 TZEN/RDP and L5/U3 voltage preparation. OpenOCD noinit, no hardware access.";
        await File.WriteAllTextAsync(Path.Combine(root, "result.txt"), summary);
        Console.WriteLine(summary);
        return 0;

        async Task CheckScriptAsync(string project, Fixture fixture, string adapter, string script)
        {
            var result = await runner.RunAsync(new(tools.Tool("openocd"),
                ["-c", "noinit; gdb port disabled; tcl port disabled; telnet port disabled",
                    "-s", tools.ResourceDirectory("openocdScripts"), "-f", $"interface/{adapter}.cfg",
                    "-c", "transport select swd", "-c", script, "-c", Checks(fixture, adapter == "stlink-hla")],
                project, TimeSpan.FromSeconds(15), environment, RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
            {
                WriteDirectories = []
            });
            var log = result.StandardOutput + result.StandardError;
            await File.WriteAllTextAsync(Path.Combine(project, $"guard-{adapter}.log"), log);
            if (!result.Success || !log.Contains("STUDIOX_GUARD_OK", StringComparison.Ordinal))

            {
                throw new InvalidOperationException($"{fixture.Part} {adapter} guard failed. " + log);
            }
            foreach (var line in log.Split('\n').Where(line => line.StartsWith("Rejected ", StringComparison.Ordinal)))
            {
                var hint = line switch
                {
                    _ when line.Contains("unreadable=", StringComparison.Ordinal) => "无法读取",
                    _ when line.Contains("optr=", StringComparison.Ordinal) && fixture.Die == 0x469 => "DBANK",
                    _ when line.Contains("optr=0x800000aa", StringComparison.Ordinal) => "TrustZone",
                    _ when line.Contains("optr=", StringComparison.Ordinal) => "RDP",
                    _ => "实板芯片身份"
                };
                if (OpenOcdDownloadDiagnostics.TargetFailure(line)?.Contains(hint, StringComparison.Ordinal) != true ||
                    !OpenOcdDownloadDiagnostics.FailureSummary(line).Contains(hint, StringComparison.Ordinal))

                {
                    throw new InvalidOperationException($"Missing {hint} diagnosis for {line}");
                }
                rejections++;
            }
        }
    }

    private static string Checks(Fixture f, bool hla)
    {
        // L1 部分批次只使用低字节，另有批次以 0/1 区分 384/256 KiB。
        var raw = f.Die switch
        {
            0x429 => 0xAB00 | f.KiB,
            0x436 => f.KiB == 384 ? 0 : 1,
            _ => f.KiB
        };
        var wrongSize = f.Die == 0x436 ? 1 - raw : raw - f.KiB / 2;
        var wrongCpu = f.Cpu == 0xC24 ? 0xC23 : 0xC24;
        var options = f.Cpu == 0xD21 ? 0x40022040 : 0x40022020;
        var extra = f switch
        {
            { Cpu: 0xD21 } => "reject optr 0x800000aa; reject optr 0x55; reject optr 0x00; reject optr 0xcc",
            { Die: 0x469, KiB: < 512 } => "reject optr 0x004000aa",
            { Die: 0x469 } => "set optr 0x004000aa; studiox_check_target",
            { Die: 0x436 } => $"reject size {f.KiB}",
            _ => ""
        };
        return $$$"""
            set selected [target current]
            if {[$selected cget -type] ne "{{{(hla ? "hla_target" : "cortex_m")}}}" ||
                [$selected cget -event reset-init] ne "" || [$selected cget -event reset-start] ne ""} {
                error "UNEXPECTED_TARGET $selected"
            }
            set core 0x410f{{{f.Cpu:x3}}}1
            set die 0x20000{{{f.Die:x3}}}
            set size {{{raw}}}
            set optr 0x000100aa
            set unreadable 0
            proc read_memory {address width count} {
                global core die size optr unreadable
                if {$count != 1} {error UNEXPECTED_READ_COUNT}
                if {$address == 0xe000ed00 && $width == 32} {return [list $core]}
                if {$address == 0x{{{f.IdAddress:x8}}} && $width == 32} {return [list $die]}
                if {$address == 0x{{{options:x8}}} && $width == 32} {return [list $optr]}
                if {$address == 0x{{{f.SizeAddress:x8}}} && $width == 16} {
                    if {$unreadable == 1} {error SIZE_READ_FAILED}
                    if {$unreadable == 2} {return [list]}
                    if {$unreadable == 3} {return [list $size $size]}
                    return [list $size]
                }
                error "UNEXPECTED_READ $address $width"
            }
            proc reject {field value} {
                upvar #0 $field current
                set saved $current
                set current $value
                set denied [catch {studiox_check_target} reason]
                set current $saved
                if {!$denied || [string match "*UNEXPECTED_READ*" $reason]} {
                    error "GUARD_FAILED $field=$value $reason"
                }
                echo "Rejected $field=$value $reason"
            }
            studiox_check_target
            reject core 0x410f{{{wrongCpu:x3}}}1
            reject die [expr {$die ^ 1}]
            reject size {{{wrongSize}}}
            reject size 0xffff
            reject unreadable 1
            reject unreadable 2
            reject unreadable 3
            {{{extra}}}
            {{{(f.Die switch { 0x454 => U3VoltageChecks, 0x472 => L5VoltageChecks, _ => "" })}}}
            echo STUDIOX_GUARD_OK
            shutdown
            """;
    }

    // 独立模拟复位后的低电压档位、升压器和外设时钟。禁止越界写和继续擦写。
    private const string VoltageChecks = """
        set resets 0
        proc reset {mode} {
            if {$mode ne "halt"} {error UNEXPECTED_RESET}
            incr ::resets
        }
        proc expect_timeout {} {
            if {![catch {studiox_prepare_flash} message] || ![string match "*STUDIOX_STM32_VOS*not ready*" $message]} {
                error "BAD_VOS_TIMEOUT $message"
            }
        }
        """;

    private const string L5VoltageChecks = VoltageChecks + "\n" + """
        set rcc 0x800
        set cr1 0x401
        proc read_memory {address width count} {
            if {$width != 32 || $count != 1} {error UNEXPECTED_WIDTH}
            if {$address == 0x40021058} {return $::rcc}
            if {$address == 0x40007000 && $::rcc == 0x10000800} {return $::cr1}
            if {$address == 0x40007014} {return $::sr2}
            error UNEXPECTED_READ
        }
        proc mww {address value} {
            if {$address == 0x40021058 && $value == 0x10000800} {set ::rcc $value; return}
            if {$address == 0x40007000 && $value == 0x201} {set ::cr1 $value; return}
            error "UNEXPECTED_WRITE $address $value"
        }
        set sr2 0x400
        expect_timeout
        set sr2 0
        studiox_prepare_flash
        if {$resets != 1 || $cr1 != 0x201} {error "BAD_VOS_TRANSITION"}
        """;

    private const string U3VoltageChecks = VoltageChecks + "\n" + """
        set rcc 0
        set booster 0
        set vos 0x20002
        proc read_memory {address width count} {
            if {$width != 32 || $count != 1} {error UNEXPECTED_WIDTH}
            if {$address == 0x40030c94} {return $::rcc}
            if {$address == 0x40030c28} {return $::booster}
            if {$address == 0x4003080c && $::rcc == 4} {return $::vos}
            error UNEXPECTED_READ
        }
        proc mww {address value} {
            global rcc vos booster ready
            if {$address == 0x40030c94 && $value == 4} {set rcc $value; return}
            if {$address == 0x40030c28 && $value == 1} {set booster $value; return}
            if {$address == 0x4003080c && $booster == 1 && ($value & 0x103) == 0x101} {
                set vos [expr {$ready | 0x101}]
                return
            }
            error "UNEXPECTED_WRITE $address $value"
        }
        foreach ready {0x10000 0x1000000} {expect_timeout}
        set ready 0x1010000
        studiox_prepare_flash
        if {$resets != 2 || $vos != 0x1010101} {error "BAD_VOS_TRANSITION"}
        """;
}
