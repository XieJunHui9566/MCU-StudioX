using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;
using StudioX.Packages;

internal static class NonAsciiStm32Checks
{
    public static async Task<int> RunAsync(string packArchive, string runtime, string output)
    {
        var root = Path.GetFullPath(output);
        if (Directory.Exists(root))
        {
            throw new InvalidOperationException("Use a new validation directory.");
        }
        var data = Path.Combine(root, "user-data");
        ToolWorkspace.Configure(data);
        var pack = await new PackRepository(Path.Combine(data, "packs")).ImportAsync(packArchive);
        var tools = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var project = Path.Combine(root, "中文 调试", "发光二极管");
        await new ProjectService().CreateAsync(pack, "STM32F103C8", "hal", "发光二极管", project);
        var build = await new BuildService(tools, userDataDirectory: data).BuildAsync(project);
        if (!build.Success)
        {
            throw new InvalidOperationException(build.Log);
        }

        var downloads = new OpenOcdService(tools);
        await downloads.SaveOptionsAsync(project, new("stlink", 1000));
        var prepared = await HardwareDebugPreparer.PrepareAsync(project, downloads);
        var plan = OpenOcdDebugPlanner.Create(project, prepared.Configuration, prepared.Tools, prepared.Elf);
        var image = Path.GetRelativePath(project, prepared.Elf).Replace('\\', '/');
        if (!plan.SymbolCommands.Contains("-file-exec-and-symbols " + MiRecord.Quote(image)) ||
            !plan.AttachCommands.Contains("-interpreter-exec console " + MiRecord.Quote($"monitor verify_image \"{image}\" 0 elf")) ||
            !plan.OpenOcdArguments.Contains("device/" + prepared.Configuration.OpenOcd.TargetScript))

        {
            throw new InvalidOperationException("GDB and OpenOCD must use the project-relative snapshot and chip script.");
        }

        const string entry = "src/main.c";
        var main = Path.GetFullPath(entry, project);
        var line = Array.FindIndex(await File.ReadAllLinesAsync(main), text => text.Contains("System_Init();", StringComparison.Ordinal)) + 1;
        await using (var local = await GdbProcessTransport.StartLocalAsync(prepared))
        {
            var lines = await local.Adapter.SendAsync("-symbol-list-lines main.c");
            if (line < 1 || lines.Get("lines")?.Values.Any(item => item.String("line") == line.ToString()) != true)

            {
                throw new InvalidOperationException("GDB did not resolve the F103 source line.");
            }
            var result = await local.Adapter.SendAsync($"-break-insert -f \"{entry}:{line}\"");
            var point = result.Get("bkpt");
            if (point is null || point.String("addr") == "<PENDING>" ||
                !Path.GetFullPath(point.String("fullname"), project).Equals(main, StringComparison.OrdinalIgnoreCase))

            {
                throw new InvalidOperationException("GDB could not bind " + main + ":" + line + " / " + point?.String("fullname"));
            }
            var address = Convert.ToUInt32(point.String("addr"), 16);
            var record = new FaultEvidence(1, "STM32F103C8", "offline", DateTimeOffset.UtcNow,
                null, null, null, null, address, null, "synthetic");
            var located = await new FirmwareFaultService(tools).SymbolizeAsync(project, new(record, [], [address]));
            if (located.ElfSha256 is null || !located.SymbolInformation.Contains("main.c", StringComparison.Ordinal))

            {
                throw new InvalidOperationException("Offline ELF lookup failed. " + located.SymbolInformation);
            }
            Console.WriteLine("PASS isolated offline GDB resolved main.c from a verified ELF");
        }

        // 仅解析普通附加参数并用 Tcl 读取快照。复位、连接探针及 GDB attach 命令都不执行。
        if (plan.OpenOcdArguments.Any(arg => arg.StartsWith("init", StringComparison.Ordinal)))

        {
            throw new InvalidOperationException("Unsafe startup command in offline test.");
        }
        var script = $"set f [open \"{image}\" rb]; set magic [read $f 4]; close $f; " +
            "if {$magic ne \"\\x7fELF\"} {error WRONG_ELF}; echo STUDIOX_F103_ELF_OK; shutdown";
        var parsed = await new ProcessRunner().RunAsync(new(plan.OpenOcd,
            ["-c", "noinit", .. plan.OpenOcdArguments, "-c", script], project, TimeSpan.FromSeconds(15),
            ToolsetEnvironment.Create(prepared.Tools), RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
        {
            WriteDirectories = []
        });
        var log = parsed.StandardOutput + parsed.StandardError;
        await File.WriteAllTextAsync(Path.Combine(root, "openocd-noinit.log"), log);
        if (!parsed.Success || !log.Contains("STUDIOX_F103_ELF_OK", StringComparison.Ordinal))

        {
            throw new InvalidOperationException(log);
        }
        // 离线模拟 OpenOCD 在监听前退出。脚本在配置阶段直接终止，不加载目标，也不执行 init。
        // 经过生产管道和进程回收逻辑，确认 exit=1 不会遮住 stderr 里的可操作诊断。
        const string blocker = "offline-stlink-error.cfg";
        const string firmware = "The firmware in the ST-Link adapter only supports deprecated HLA.";
        await File.WriteAllTextAsync(Path.Combine(project, "device", blocker), $"noinit\nerror {{{firmware}}}\n");
        var fixture = prepared with
        {
            Configuration = prepared.Configuration with
            {
                OpenOcd = prepared.Configuration.OpenOcd with
                {
                    TargetScript = blocker
                }
            },
            LogPath = Path.Combine(root, "offline-stlink-error.log")
        };
        var failurePlan = OpenOcdDebugPlanner.Create(project, fixture.Configuration, fixture.Tools, fixture.Elf);
        if (!failurePlan.OpenOcdArguments.Contains("device/" + blocker) ||
            failurePlan.OpenOcdArguments.Any(arg => arg.StartsWith("init", StringComparison.Ordinal)))

        {
            throw new InvalidOperationException("Missing noinit fixture.");
        }
        try
        {
            var (unexpected, _) = await GdbProcessTransport.StartAsync(fixture, default);
            await unexpected.DisposeAsync();
            throw new InvalidOperationException("OpenOCD did not terminate at the offline fixture.");
        }
        catch (StudioXException ex) when (ex.Code == "DEBUG_STLINK_FIRMWARE" && ex.Message.Contains(firmware) &&
            ex.InnerException is StudioXException { Code: "DEBUG_PROCESS_EXIT" })
        {
        }
        var summary = $"PASS STM32F103C8 / ST-Link / {main}:{line} / native HAL build, GDB symbols and breakpoint, OpenOCD noinit script and ELF, simulated early firmware error. No probe connection.";
        await File.WriteAllTextAsync(Path.Combine(root, "result.txt"), summary);
        Console.WriteLine(summary);
        return 0;
    }
}
