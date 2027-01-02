using System.Text.Json;
using System.Text.RegularExpressions;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

internal static class F103StLinkChecks
{
    public static async Task<int> RunAsync(string runtime, string output)
    {
        var root = Path.GetFullPath(output);
        Check(!Directory.Exists(root), "Use a new validation directory.");
        Directory.CreateDirectory(root);
        ToolWorkspace.Configure(Path.Combine(root, "user-data"));
        var catalog = new ToolsetCatalog(Path.GetFullPath(Path.Combine(runtime, "toolsets")));
        var downloads = new OpenOcdService(catalog);
        var tools = await catalog.ResolveAsync(CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion,
            CubeMxImportService.CompilerId, default);
        async Task<DownloadConfiguration> FixtureAsync(string model)
        {
            var project = new ProjectManifest(1, model, "", "", "", model, "", CubeMxImportService.ToolsetId,
                CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId, ProjectKind.CubeMx,
                new("test.ioc", "cmake/gcc-arm-none-eabi.cmake", null));
            var path = Path.Combine(root, model);
            await JsonStore.WriteAsync(Path.Combine(path, ".studiox/project.json"), project);
            await File.WriteAllTextAsync(Path.Combine(path, "test.ioc"), $"Mcu.CPN={model}\nProjectManager.ProjectName={model}\n");
            return await downloads.ConfigurationAsync(path) ?? throw new InvalidOperationException("No profile for " + model);
        }
        OpenOcdDebugPlan Plan(DownloadConfiguration config, bool hla = false, bool reset = false)
        {
            var path = Path.Combine(root, config.Device.Id);
            return OpenOcdDebugPlanner.Create(path, config, tools, Path.Combine(path, "debug.elf"),
                tclPort: 46666, connectUnderReset: reset, useStLinkHla: hla);
        }

        var f103 = await FixtureAsync("STM32F103C8T6");
        CheckDiagnostics(f103);
        using var source = typeof(OpenOcdService).Assembly.GetManifestResourceStream("StudioX.Engine.Resources.stm32-download.json")!;
        using var devices = await JsonDocument.ParseAsync(source);
        var count = 0;
        foreach (var entry in devices.RootElement.GetProperty("devices").EnumerateArray())
        {
            var id = entry.GetProperty("id").GetString()!;
            if (!id.StartsWith("STM32F103", StringComparison.Ordinal))
            {
                continue;
            }
            var config = await FixtureAsync(id);
            foreach (var hla in new[] { false, true })
            {
                var args = Plan(config, hla).OpenOcdArguments;
                Check(args.Contains("adapter speed 1000") && args.Contains(entry.GetProperty("targetScript").GetString()!) &&
                    config.Device.FlashBytes == entry.GetProperty("flashBytes").GetUInt32(), "Mismatched F103 plan for " + id);
            }
            count++;
        }
        Check(count >= 29, "F103 device coverage regressed.");
        var f407 = await FixtureAsync("STM32F407ZGT6");
        var h743 = await FixtureAsync("STM32H743ZIT6");
        var l031 = await FixtureAsync("STM32L031K6T6");
        var dap = f103 with
        {
            Options = new("cmsis-dap", 2000)
        };
        Check(Plan(dap).OpenOcdArguments.Contains("adapter speed 1000") &&
            Plan(f407, hla: true).OpenOcdArguments.Contains("adapter speed 2000") &&
            Plan(h743).OpenOcdArguments.Contains("adapter speed 1800") &&
            Plan(l031).OpenOcdArguments.Contains("adapter speed 300"), "STM32 SWD speeds.");
        var saved = f407 with
        {
            Options = new("stlink", 400, "A1")
            {
                UseStLinkHla = true
            }
        };
        var f407Path = Path.Combine(root, f407.Device.Id);
        await downloads.SaveOptionsAsync(f407Path, saved.Options);
        Check((await downloads.ConfigurationAsync(f407Path))?.Options == saved.Options &&
            Plan(saved).OpenOcdArguments.Any(arg => arg.EndsWith("stlink.cfg", StringComparison.Ordinal)),
            "Saved download HLA must not force debug HLA.");
        Check(Stm32SwdPolicy.TransferTimeout(l031, 512, 2) == TimeSpan.FromMinutes(2) &&
            Stm32SwdPolicy.TransferTimeout(h743 with
            {
                Options = new("cmsis-dap", 100)
            }, 2097152, 2) > TimeSpan.FromMinutes(2) &&
            Stm32SwdPolicy.TransferTimeout(dap, ulong.MaxValue, 2) == TimeSpan.FromMinutes(30), "SWD verification deadline");
        foreach (var unsupported in new[] { dap, h743 })
        {
            try
            {
                Plan(unsupported, reset: true);
                throw new InvalidOperationException("Unexpected connect_assert_srst.");
            }
            catch (StudioXException ex) when (ex.Code == "DEBUG_RESET_CONNECT")
            {
            }
        }
        try
        {
            Plan(dap, hla: true);
            throw new InvalidOperationException("Unexpected HLA fallback.");
        }
        catch (StudioXException ex) when (ex.Code == "DEBUG_STLINK_HLA")
        {
        }
        foreach (var (notice, code) in new[] {
            ("Error: unable to find a matching CMSIS-DAP device", "DEBUG_DAP_USB"),
            ("Error: Error connecting DP: cannot read IDR", "DEBUG_DAP_SWD"),
            ("Warn : UNEXPECTED idcode", "DEBUG_DAP_ID") })
        {
            var diagnosis = Stm32SwdPolicy.Diagnose(dap, notice);
            Check(diagnosis?.Code == code && !diagnosis.Value.Advice.Contains("ST-Link") &&
                !diagnosis.Value.Advice.Contains("NRST"), "Wrong DAP diagnosis " + notice);
        }
        Check(Stm32SwdPolicy.Diagnose(h743, "target not examined")?.Advice.Contains("NRST") == false &&
            Stm32SwdPolicy.Diagnose(l031, "target not examined")?.Advice.Contains("100 kHz") == true,
            "Suggested an unsupported reset or a higher SWD speed.");

        foreach (var hla in new[] { false, true })
        {
            var probe = hla ? "stlink-hla" : "stlink";
            var slow = Plan(f103 with
            {
                Options = new("stlink", 400, "ABCDEF012345")
            }, hla);
            Check(slow.OpenOcdArguments.Contains("adapter speed 400") &&
                slow.OpenOcdArguments.Contains("adapter serial \"ABCDEF012345\""), "User SWD speed or serial changed.");
            var plan = Plan(f103, hla);
            var args = plan.OpenOcdArguments;
            Check(args.Contains(Path.Combine(tools.ResourceDirectory("openocdScripts"), "interface", probe + ".cfg")) &&
                args.Contains("transport select swd") && args.Contains("adapter speed 1000"), "Wrong F103 probe or speed.");
            Check(args.Contains("gdb flash_program disable") &&
                args.Contains("$_TARGETNAME configure -work-area-size 0 -work-area-backup 1"), "Missing Flash/RAM protection.");
            var identify = Array.FindIndex(plan.AttachCommands, cmd => cmd.Contains("monitor studiox_check_target", StringComparison.Ordinal));
            var verify = Array.FindIndex(plan.AttachCommands, cmd => cmd.Contains("monitor verify_image", StringComparison.Ordinal));
            Check(identify >= 0 && verify > identify && !plan.InitializeCommands.Any(cmd => cmd.Contains("target-download", StringComparison.Ordinal)),
                "Identity/ELF checks missing or implicit download enabled.");

            // 复位计划只检查差异，绝不传给进程。普通附加也要先拒绝任何显式 init 或复位。
            var reset = Plan(f103, hla, reset: true);
            const string resetConfig = "reset_config srst_only srst_nogate connect_assert_srst";
            Check(reset.OpenOcdArguments.Contains(resetConfig) &&
                reset.OpenOcdArguments[^1] == "init; reset halt; echo STUDIOX_RESET_HALTED" &&
                reset.AttachCommands.SequenceEqual(plan.AttachCommands), "Explicit reset plan changed.");
            Check(!args.Any(arg => Regex.IsMatch(arg, @"(?:^|[\s;{])(?:init|reset|reset_config|flash\s+write_image)(?:[\s;}]|$)")),
                "Refusing to run an active OpenOCD plan.");
            var result = await new ProcessRunner().RunAsync(new(plan.OpenOcd,
                ["-c", "noinit", .. args, "-c", GuardChecks], root, TimeSpan.FromSeconds(15),
                ToolsetEnvironment.Create(tools), RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
            {
                WriteDirectories = []
            });
            var log = result.StandardOutput + result.StandardError;
            await File.WriteAllTextAsync(Path.Combine(root, probe + ".log"), log);
            Check(result.Success && log.Contains(hla ? "STUDIOX_HLA=1" : "STUDIOX_HLA=0", StringComparison.Ordinal) &&
                log.Contains("STUDIOX_F103_OK", StringComparison.Ordinal) &&
                (!hla || log.Contains("STUDIOX_DETACHED_RUNNING", StringComparison.Ordinal)), log);
        }
        var summary = $"PASS {count} F103 ST-Link direct/HLA SWD plans, explicit reset plans, speed and serial, F407/H743/L031 and DAP, " +
            "identity and capacity guards, simulated HLA detach. OpenOCD noinit, no hardware access.";
        await File.WriteAllTextAsync(Path.Combine(root, "result.txt"), summary);
        Console.WriteLine(summary);
        return 0;
    }

    private static void CheckDiagnostics(DownloadConfiguration config)
    {
        var cause = new StudioXException("DEBUG_PROCESS_EXIT", "exit=1");
        const string oldFirmware = "Error: The firmware in the ST-Link adapter only supports deprecated HLA.";
        foreach (var (line, code) in new[]
        {
            (oldFirmware, "DEBUG_STLINK_FIRMWARE"),
            ("Error: libusb_open() failed with LIBUSB_ERROR_ACCESS", "DEBUG_STLINK_USB"),
            ("Error: open failed", "DEBUG_STLINK_USB"),
            ("Error: init mode failed (unable to connect to the target)", "DEBUG_STLINK_SWD"),
            ("Error: init mode failed (unable to connect to the target)\nError: open failed", "DEBUG_STLINK_SWD"),
            ("Warn : [stm32f1x.cpu] target examination failed", "DEBUG_STLINK_SWD"),
            ("Warn : UNEXPECTED idcode: 0x2ba01477", "DEBUG_STLINK_ID")
        })
        {
            var reason = OpenOcdDebugDiagnostics.Stm32SwdFailure(config, line, false, false, cause);
            Check(reason?.Code == code && reason.InnerException == cause && reason.Message.Contains(line), "Lost ST-Link error " + line);
        }
        foreach (var line in new[] { "DEPRECATED: OpenOCD support for ST-Link HLA transport will be dropped soon!",
            "Error: couldn't bind gdb to socket", "Error: diff 0 address 0x08000000" })

        {
            Check(OpenOcdDebugDiagnostics.Stm32SwdFailure(config, line, false, false, cause) is null, "False ST-Link diagnosis " + line);
        }
        Check(OpenOcdDebugDiagnostics.Stm32SwdFailure(config, oldFirmware, true, false, cause) is null, "HLA retry loop.");
    }

    // 仅读取配置值。模拟身份、容量和退出事件，HLA 没有 cortex_m 命令，不能因此跳过恢复运行。
    private const string GuardChecks = """
        if {![using_swd] || $_CPUTAPID != 0x1ba01477} {error UNEXPECTED_F103_SWD}
        echo "STUDIOX_HLA=[using_hla]"
        proc read_memory {addr width count} {
            global mockid mockkb
            if {$count != 1} {error BAD_COUNT}
            if {$addr == 0xe0042000 && $width == 32} {return [list $mockid]}
            if {$addr == 0x1ffff7e0 && $width == 16} {return [list $mockkb]}
            error BAD_ADDRESS
        }
        set mockid 0x20036410
        set mockkb 64
        studiox_check_target
        set mockkb 128
        if {![catch {studiox_check_target}]} {error CAPACITY_NOT_CHECKED}
        set mockkb 64
        set mockid 0x415
        if {![catch {studiox_check_target}]} {error ID_NOT_CHECKED}
        if {[using_hla]} {
            set on_detach [$_TARGETNAME cget -event gdb-detach]
            set resumed 0
            proc resume {} {global resumed; set resumed 1}
            proc poll {} {}
            proc target {action} {if {$action ne "current"} {error BAD_ACTION}; return fake}
            proc fake {action} {global resumed; if {$action ne "curstate" || !$resumed} {error BAD_STATE}; return running}
            proc cortex_m {args} {error CORTEX_M_NOT_IN_HLA}
            eval $on_detach
            if {!$resumed} {error NOT_RESUMED}
        }
        echo STUDIOX_F103_OK
        shutdown
        """;

    private static void Check(bool ok, string message)
    {
        if (!ok)
        {
            throw new InvalidOperationException(message);
        }
    }
}
