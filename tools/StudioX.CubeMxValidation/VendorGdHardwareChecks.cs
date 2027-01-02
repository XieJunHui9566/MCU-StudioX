using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

internal static class VendorGdHardwareChecks
{
    private sealed record Fixture(string Device, string Driver, string Tap, string Core, uint FlashKiB, uint RamKiB,
        string Density, string Registers, string FailureCases, uint? DensityWord = null);

    private const string F527Registers = "0x40023c14 0x3fffaaed 0x40023c18 0x0fffffff 0x40023e08 0 0x40013800 0";

    // 测试数据独立于生产器件表，F505 与 G553 故意使用同一组容量。
    private static readonly Fixture[] Targets =
    [
        new("GD32C221C8T6", "gd32c221_231", "0x0bf11477", "Cortex-M23", 64, 8,
            "0x1fff0be0", "0x40022020 0xa5", "reject 0x40022020 0xaa SPC"),
        new("GD32C231C8T6", "gd32c221_231", "0x0bf11477", "Cortex-M23", 64, 12,
            "0x1fff0be0", "0x40022020 0xa5", "reject 0x40022020 0xcc SPC"),
        new("GD32E535VET7", "gd32e53x", "0x0be12477", "Cortex-M33", 512, 192,
            "0x1ffff7e0", "0x40022028 0xa5", "reject 0x40022028 0xaa SPC"),
        new("GD32F502CBT6", "gd32f50x", "0x0be12477", "Cortex-M33", 128, 64,
            "0x1ffff7e0", "0x40022018 0xaa01 0x40022040 0", "reject 0x40022040 1 Protection"),
        new("GD32F503VGT6", "gd32f50x", "0x0be12477", "Cortex-M33", 1024, 128,
            "0x1ffff7e0", "0x40022018 0xaa01 0x40022040 0", "reject 0x40022040 2 Protection"),
        new("GD32F505VET7", "gd32f50x", "0x0be12477", "Cortex-M33", 512, 128,
            "0x1ffff7e0", "0x40022018 0xaa01 0x40022040 0", "reject 0x40022018 0xcc01 SPC"),
        new("GD32F527IMT7", "gd32f527", "0x0be12477", "Cortex-M33", 4096, 1024,
            "0x1fff7a20", F527Registers, """
            reject 0x1fff7a20 0x1e000240 FlashKiB
            reject 0x1fff7a20 0x10000400 RamKiB
            reject 0x40023c14 0x3fffcced SPC
            reject 0x40023c14 0xbfffaaed ReadProtection
            reject 0x40023c14 0x3ffeaaed SectorProtection0
            reject 0x40023c18 0x0ffffffe SectorProtection1
            reject 0x40023e08 1 FuseProtection
            """, 0x10000440),
        new("GD32F527IST7", "gd32f527", "0x0be12477", "Cortex-M33", 7680, 512,
            "0x1fff7a20", F527Registers, """
            reject 0x1fff7a20 0x10000440 FlashKiB
            reject 0x1fff7a20 0x1e000200 RamKiB
            reject 0x40023c14 0x3fffaafd BootBank
            reject 0x40023e08 2 FuseProtection
            reject 0x40023e08 8 FuseProtection
            reject 0x40013800 0x100 FlashSwap
            reject size 0x400000 FlashBytes
            """, 0x1e000240),
        new("GD32G533CCT7", "gd32g5x3", "0x0be12477", "Cortex-M33", 256, 64,
            "0x1fffb3e0", "0x40022020 0xaa 0x40010000 0x100", """
            reject 0x1fffb3e0 0x00800200 FlashKiB
            reject 0x40022020 0xbb SPC
            reject 0x40022020 0x4000aa OptionSwap
            reject 0x40022020 0x5080aa BootBank
            set mock(0x40022020) 0x4080aa
            studiox_check_target
            reject 0x40010000 0 FlashSwap
            """),
        new("GD32G553QET7", "gd32g5x3", "0x0be12477", "Cortex-M33", 512, 128,
            "0x1fffb3e0", "0x40022020 0xaa 0x40010000 0x100", """
            reject 0x40022020 0xcc SPC
            reject 0x40022020 0x4000aa OptionSwap
            reject 0x40022020 0x5080aa BootBank
            set mock(0x40022020) 0x4080aa
            studiox_check_target
            reject 0x40010000 0 FlashSwap
            """)
    ];

    public static async Task<int> RunAsync(string runtime, string data)
    {
        ToolWorkspace.Configure(data);
        await VendorGdF527Checks.RunAsync();
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var tools = await catalog.ResolveAsync(CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId);
        ProjectManifest Project(string id) => new(1, "test", "", "", "", id, "", CubeMxImportService.ToolsetId,
            CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId, ProjectKind.Vendor,
            Vendor: new("test.gdc", "GD32 Embedded Builder"));
        foreach (var id in new[] { "GD32C211C8T6", "GD32G533CCT6", "GD32F527IST6", "GD32F307VGT7", "GD32F303CGT7", "GD32E535VET" })

        {
            if (VendorHardware.Supports(Project(id)))
            {
                throw new InvalidOperationException($"Unsupported {id} accepted.");
            }
        }
        foreach (var id in new[]
        {
            "GD32F303CGT6", "GD32F303RGT6", "GD32F303VGT6", "GD32F303ZGT6",
            "GD32F305RGT6", "GD32F305VGT6", "GD32F305ZGT6", "GD32F307RGT6", "GD32F307VGT6", "GD32F307ZGT6",
            "GD32G533CCT7", "GD32G533MCT7", "GD32G533RCH3", "GD32G533RCT7"
        })
        {
            var f30 = id.StartsWith("GD32F30", StringComparison.Ordinal);
            var target = VendorGdTarget.Find(id) ?? throw new InvalidOperationException(id);
            var startup = !f30 ? "startup_gd32g5x3.S" :
                id.StartsWith("GD32F303", StringComparison.Ordinal) ? "startup_gd32f30x_xd.S" : "startup_gd32f30x_cl.S";
            var plan = new VendorBuildPlan("src/main.c", "firmware.ld", [], [], target.Symbols,
                [f30 ? "-mcpu=cortex-m4" : "-mcpu=cortex-m33", "-mthumb"],
                0x08000000, (f30 ? 1024u : 256u) * 1024, 0x20000000, (f30 ? 96u : 64u) * 1024);
            var config = VendorHardware.Resolve(Project(id), plan, data);
            if (target.Startup != startup || config.NeedsBoardBinding != f30 ||
                !config.RequiresPrivateImageDirectory("firmware.elf") && f30 ||
                DebugTargetProfile.Find(config.Device)?.Core != (f30 ? "Cortex-M4" : "Cortex-M33"))

            {
                throw new InvalidOperationException($"Incorrect startup, binding, staging or debug target for {id}.");
            }
        }
        Console.WriteLine("PASS all 10 F30x XD/CL binding profiles and 4 G533 layouts");
        foreach (var item in Targets)
        {
            var fpu = item.Core == "Cortex-M33";
            string[] cpu = fpu ? ["-mcpu=cortex-m33", "-mthumb", "-mfloat-abi=hard", "-mfpu=fpv5-sp-d16"] :
                ["-mcpu=cortex-m23", "-mthumb"];
            var plan = new VendorBuildPlan("main.c", "firmware.ld", [], [], [], cpu, 0x08000000, item.FlashKiB * 1024,
                0x20000000, item.RamKiB * 1024);
            var project = Project(item.Device);
            var config = VendorHardware.Resolve(project, plan, data);
            var target = DebugTargetProfile.Find(config.Device);
            if (target?.Core != item.Core || target.HasFpu != fpu ||
                config.TargetScriptText?.Contains($"flash bank {item.Driver}.flash {item.Driver} ") != true ||
                !config.TargetScriptText.Contains("-expected-id " + item.Tap))

            {
                throw new InvalidOperationException($"Incorrect profile for {item.Device}.");
            }
            foreach (var bad in new[] { plan with { RamBytes = 4096 }, plan with { FlashOrigin = 0x08001000 },
                         plan with { CpuFlags = ["-mcpu=cortex-m4", "-mthumb"] }, plan with { CpuFlags = [.. cpu, "-mfpu=fpv4-sp-d16"] } })
            {
                try
                {
                    VendorHardware.Resolve(project, bad, data);
                }
                catch (StudioXException ex) when (ex.Code == "VENDOR_TARGET")
                {
                    continue;
                }
                throw new InvalidOperationException($"Wrong layout or core accepted for {item.Device}.");
            }
            var download = OpenOcdService.CreateArguments(data, config, config.Options, tools, "firmware.elf", "elf");
            var debug = OpenOcdDebugPlanner.Create(data, config, tools, "firmware.elf");
            var driver = VendorOpenOcd.Gd32(data);
            if (!download[^1].StartsWith("init; reset halt; studiox_check_target;", StringComparison.Ordinal) ||
                !debug.AttachCommands.Any(c => c.Contains("monitor studiox_check_target")) ||
                debug.OpenOcd != driver.Executable || !download.Contains(config.TargetScriptText))

            {
                throw new InvalidOperationException($"Missing GD32 driver or target check for {item.Device}.");
            }
            using var lease = driver.Acquire();
            var args = debug.OpenOcdArguments.Select(arg => arg == "gdb port 3333" ? "gdb port disabled" : arg).ToArray();
            if (args.Any(s => s.StartsWith("init", StringComparison.Ordinal) || s.Contains("write_image")) ||
                !args.Contains(config.TargetScriptText) || new[] { "gdb", "telnet", "tcl" }.Any(port =>
                    !args.Where(a => a.StartsWith(port + " port ", StringComparison.Ordinal)).SequenceEqual([port + " port disabled"])))

            {
                throw new InvalidOperationException("Expected an offline command with no active ports.");
            }
            var result = await new ProcessRunner().RunAsync(new(debug.OpenOcd,
                ["-c", "noinit", .. args, "-c", Simulate(item), "-c", "echo STUDIOX_GD_OK", "-c", "shutdown"],
                "", TimeSpan.FromSeconds(15), ToolsetEnvironment.Create(tools), RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
            {
                WriteDirectories = []
            });
            var output = result.StandardOutput + result.StandardError;
            if (!result.Success || !output.Contains("STUDIOX_GD_OK") || output.Contains("Error:"))

            {
                throw new InvalidOperationException(output);
            }
            Console.WriteLine($"PASS {item.Device} {item.Driver} {item.Core} noinit, density, protection, flash banks.");
        }
        return 0;
    }

    private static string Simulate(Fixture item) => FormattableString.Invariant($$"""
        array set mock {
            0xe000ed00 {{(item.Core == "Cortex-M33" ? "0x410fd213" : "0x410fd201")}}
            {{item.Density}} {{item.DensityWord ?? ((item.RamKiB << 16) | item.FlashKiB)}}
            {{item.Registers}}
            base 0x08000000 size {{item.FlashKiB * 1024}}
        }
        proc studiox_read {addr} {return $::mock($addr)}
        proc studiox_flash_bank {} {return [list base $::mock(base) size $::mock(size)]}
        proc reject {addr value field} {
            set old $::mock($addr)
            set ::mock($addr) $value
            if {![catch {studiox_check_target} err] || [string first "STUDIOX_TARGET_MISMATCH" $err] < 0 || [string first $field $err] < 0} {
                error "Expected rejection for $field, got $err"
            }
            set ::mock($addr) $old
        }
        studiox_check_target
        reject 0xe000ed00 0x410fc241 CPU
        reject {{item.Density}} 0xffffffff FlashKiB
        reject {{item.Density}} {{(item.DensityWord.HasValue ? item.FlashKiB << 16 : item.FlashKiB)}} RamKiB
        reject base 0 FlashBase
        reject size 0 FlashBytes
        {{item.FailureCases}}
        """);
}
