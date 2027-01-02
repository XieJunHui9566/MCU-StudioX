using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

internal static class InterconnectChecks
{
    internal static async Task RunAsync(string tools, string directory, string archive, bool build)
    {
        var output = Path.GetFullPath(directory);
        if (Directory.Exists(output))
        {
            throw new IOException("Use a new validation directory.");
        }
        Directory.CreateDirectory(output);
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        var catalog = new ToolsetCatalog(Path.GetFullPath(tools));
        var planner = new Ag32PinPlanService(catalog);
        var root = Path.Combine(output, "片内互联");
        var project = await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "bridge_test", root, enableAg32Logic: true);
        var top = Path.Combine(root, "logic/user_logic.v");
        var ve = Path.Combine(root, "logic/pins.ve");
        var main = Path.Combine(root, "src/main.c");
        var original = await File.ReadAllTextAsync(top);
        var snap = await planner.ReadAsync(root);
        Check(snap.Interconnect?.CanDeclare == true && snap.CanEdit, "empty template accepts new ports " + string.Join(" ", snap.Diagnostics));
        Ag32InterconnectLink tx = new("GPIO4_2", new("command", "INPUT", 2, 0), 3);
        Ag32InterconnectLink rx = new("GPIO5_1", new("feedback", "OUTPUT", 2, 0));
        var preview = Ag32PinPlanService.PreviewInterconnect(snap, [tx, rx]);
        var ascending = new Ag32InterconnectLink("GPIO4_2", new("ascending", "INPUT", 5, 7), 5);
        Check(ascending.Signal(0) == "ascending[7]" && ascending.Signal(2) == "ascending[5]" &&
            ascending.Bit(2) == "GPIO4_4" && ascending.Mask == 0x1C, "ascending bus preview matches hardware bit order");
        var space = Ag32PinPlanService.FindInterconnectSpace(snap, [tx, rx], "GPIO4", 3);
        Check(space == "GPIO4_5" && Ag32PinPlanService.FindInterconnectSpace(snap, [tx], "GPIO4", 4) is { } other &&
            !other.StartsWith("GPIO4_", StringComparison.Ordinal), "free range stays in bank or moves intact");
        var used = snap with
        {
            Assignments = [new("GPIO4_0", 2)]
        };
        Check(Ag32PinPlanService.FindInterconnectSpace(used, [tx], "GPIO4", 2) == "GPIO4_5", "skip physical pin and bus");
        Check(preview.Header.Contains("0x1Cu") && preview.Initialization.Contains("0x0Cu") && preview.Header.Contains(">> 1"), "shifted GPIO mask and initial value");
        Reject(() => Ag32PinPlanService.PreviewInterconnect(snap, [tx, rx with { Gpio = "GPIO4_4" }]), "overlap");
        Reject(() => Ag32PinPlanService.PreviewInterconnect(snap, [tx with { Gpio = "GPIO4_6" }]), "bank boundary");
        Reject(() => Ag32PinPlanService.PreviewInterconnect(snap, [tx with { Initial = 8 }]), "value range");
        Reject(() => Ag32PinPlanService.PreviewInterconnect(snap, [rx with { RegisterWrite = true }]), "FPGA output rejects write register");
        var first = await planner.ApplyInterconnectAsync(root, snap, [tx, rx]);
        var declared = await File.ReadAllTextAsync(top);
        Check(declared.ReplaceLineEndings().Replace(preview.Declarations.ReplaceLineEndings(), "") ==
            original.ReplaceLineEndings(), "new ports only, business logic untouched");
        snap = await planner.ReadAsync(root);
        Check(snap.Interconnect!.Links.SequenceEqual(new[] { tx, rx }) && snap.VerilogSignature == first.Snapshot.VerilogSignature, "reopen links and port signature");
        await RejectAsync(() => planner.ApplyAsync(root, snap, [new("GPIO4_3", 2)], snap.Clocks), "external pin conflicts with internal bank");
        await File.WriteAllTextAsync(top, declared.Replace("endmodule", "    assign feedback = command;\nendmodule"));
        await RejectAsync(() => planner.ApplyInterconnectAsync(root, snap, []), "stale Verilog draft");
        snap = await planner.ReadAsync(root);
        var custom = await File.ReadAllTextAsync(top);
        var applied = await planner.ApplyInterconnectAsync(root, snap, [tx, rx]);
        Check(applied.Snapshot.SourceSha256 == snap.SourceSha256, "identical links preserve VE bytes");
        Check(await File.ReadAllTextAsync(top) == custom, "existing top byte content preserved");
        var adapter = await File.ReadAllTextAsync(Path.Combine(applied.ConstraintDirectory, "pins.vx"));
        Check(adapter.Contains(".command({sx_link_command_2_in, sx_link_command_1_in, sx_link_command_0_in})") &&
            adapter.Contains("assign sx_link_command_0_in = sx_link_command_0_out_data & sx_link_command_0_out_en;"), "real converter triplets bound in order");
        var saved = await File.ReadAllTextAsync(ve);
        await File.WriteAllTextAsync(ve, saved.Replace("GPIO4_2 sx_link_command_0", "GPIO4_1 sx_link_command_0"));
        Check(!(await planner.ReadAsync(root)).CanEdit, "edited mapping rejected");
        await File.WriteAllTextAsync(ve, saved);
        var unbound = await planner.ApplyInterconnectAsync(root, snap, []);
        Check(unbound.Snapshot.Interconnect!.Links.Length == 0 && await File.ReadAllTextAsync(top) == custom &&
            !(await File.ReadAllTextAsync(Path.Combine(root, Ag32SystemSupport.HeaderPath))).Contains(tx.Function),
            "disconnect removes generated functions, keeps user Verilog");
        var header = Path.Combine(root, Ag32SystemSupport.HeaderPath);
        var headerBefore = await File.ReadAllBytesAsync(header);
        var veBefore = await File.ReadAllTextAsync(ve);
        await File.AppendAllTextAsync(header, "\n// local edit");
        await RejectAsync(() => planner.ApplyInterconnectAsync(root, unbound.Snapshot, [tx, rx, new("GPIO6_0", new("ready", "INPUT", 0, 0))]),
            "edited generated header blocks pending port insert");
        Check(await File.ReadAllTextAsync(top) == custom && await File.ReadAllTextAsync(ve) == veBefore, "rollback keeps VE and Verilog");
        await File.WriteAllBytesAsync(header, headerBefore);
        var clocked = tx with
        {
            RegisterWrite = true
        };
        var savedClocked = await planner.ApplyInterconnectAsync(root, unbound.Snapshot, [clocked, rx with { Gpio = "GPIO4_5" }]);
        var ready = await planner.ReadAsync(root);
        Check(ready.Interconnect!.Links[0] == clocked && (await File.ReadAllTextAsync(ve)).Contains("GPIO4_2 3 SYS_REG") &&
              (await File.ReadAllTextAsync(header)).Contains("SYSCLK"), "one-cycle selection survives save and reopen");
        var bridge = await File.ReadAllTextAsync(Path.Combine(savedClocked.ConstraintDirectory, "pins.vx"));
        Check(bridge.Contains("always @(posedge sys_gck)") && bridge.Contains("sys_resetn & sx_link_command_0_out_data & sx_link_command_0_out_en") &&
            await File.ReadAllTextAsync(top) == custom, "registered wrapper keeps the user module untouched");
        var legacy = Path.Combine(output, "FreeRTOS逻辑");
        await new ProjectService().CreateAsync(pack, project.DeviceId, "freertos-mcu", "legacy_test", legacy, enableAg32Logic: true);
        // 新包使用空逻辑骨架。旧版回环仅作回归对照，不能覆盖新建工程的实际输入。
        var template = pack.Manifest.Devices.Single(d => d.Id == project.DeviceId).Templates.Single(t => t.Id == "freertos-mcu");
        var loop = Path.Combine(legacy, "logic/user_logic.v");
        var created = await File.ReadAllTextAsync(loop);
        var old = await planner.ReadAsync(legacy);
        if (template.Ag32Sources is { } source)
        {
            var packaged = await File.ReadAllTextAsync(PathBoundary.Resolve(pack.RootDirectory, source.VerilogFile));
            var expected = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures/freertos-loop.v"));
            const string direct = "assign logic_rx_in = resetn & logic_tx_out_en & logic_tx_out_data;";
            Check(created.ReplaceLineEndings("\n").EndsWith(expected.ReplaceLineEndings("\n"), StringComparison.Ordinal) &&
                created.Contains("always @(posedge sys_clock) rx_level <=") && created.Contains("assign logic_rx_in = rx_level;") &&
                !created.Contains(direct), packaged.Contains(direct)
                    ? "legacy FreeRTOS direct loop upgraded to one cycle on creation"
                    : "registered FreeRTOS loop preserved on creation");
            Check((await File.ReadAllTextAsync(Path.Combine(legacy, Ag32SystemSupport.SourcePath))).Contains("STUDIOX_AG32_LOGIC_LOOPBACK"),
                "legacy initialization preserved");
            Check(old.Interconnect?.Manual.Length == 2, "existing FreeRTOS manual links visible");
            Check(Ag32PinPlanService.FindInterconnectSpace(old, [], "GPIO4", 2) == "GPIO4_2", "space excludes manual links");
            Reject(() => Ag32PinPlanService.PreviewInterconnect(old, [tx with { Gpio = "GPIO4_0" }]), "reserved manual GPIO");
        }
        else
        {
            Check(created == original && old.Interconnect is { Manual.Length: 0, Links.Length: 0, Ips.Length: 0, CanDeclare: true },
                "empty FreeRTOS logic accepts new ports without preconfigured IP");
            Check(Ag32PinPlanService.FindInterconnectSpace(old, [], "GPIO4", 2) == "GPIO4_0", "GPIO4 is fully available");
        }
        if (!build)
        {
            return;
        }
        Check(ready.Clocks is { SysMhz: 200, BusMhz: 100 } && old.Clocks == ready.Clocks, "template default 200/100 MHz preserved");
        await File.WriteAllTextAsync(main, """
            #include "StudioX_System.h"
            volatile uint8_t result;
            int main(void)
            {
                while (1)
                {
                    FPGA_command_Write(5);
                    result = FPGA_feedback_Read();
                }
            }
            """);
        var native = new StudioX.Engine.Hdl.Ag32NativeBuildService(catalog);
        foreach (var folder in new[] { root, legacy })
        {
            if (folder == legacy)
            {
                Check(await File.ReadAllTextAsync(loop) == created, "first FreeRTOS joint build uses unmodified generated Verilog");
            }
            var result = await new BuildService(catalog).BuildAsync(folder);
            await File.WriteAllTextAsync(Path.Combine(output, folder == root ? "joint.log" : "rtos.log"), result.Log);
            Check(result.Success && result.Log.Contains("片内逻辑时序"), Path.GetFileName(folder) + " MCU + FPGA joint build");
            var routed = Path.Combine(folder, ".build/ag32-logic/latest");
            var sdc = await File.ReadAllTextAsync(Path.Combine(routed, "studiox-clocks.sdc"));
            var report = await File.ReadAllTextAsync(Path.Combine(routed, "coverage.rpt"));
            var blank = folder == legacy && template.Ag32Sources is null;
            var timing = await File.ReadAllTextAsync(Path.Combine(routed, "fmax.rpt"));
            Check(report.Contains("coverage: 100.0%") && !report.Contains("Uncovered connection:") &&
                sdc.Contains("{gclksw_gen|clkin}] 5") && sdc.Contains("{pll_inst|clkfb}] 5") &&
                !sdc.Contains("set_false_path") && !sdc.Contains("set_multicycle_path") &&
                (blank ? timing.Contains("PIN_HSE to gclksw_gen") : timing.Contains("200.000MHz")),
                Path.GetFileName(folder) + " 200 MHz fixed clock routing and full coverage");
            _ = await native.RequireImageAsync(folder);
            Check(true, "verified native timing and image receipt");
        }
    }

    private static void Check(bool ok, string name)
    {
        if (!ok)
        {
            throw new InvalidOperationException(name);
        }
        Console.WriteLine("PASS " + name);
    }

    private static void Reject(Action run, string label)
    {
        try
        {
            run();
        }
        catch (StudioXException e) when (e.Code == "AG32_INTERCONNECT")
        {
            Check(true, label);
            return;
        }
        throw new InvalidOperationException(label);
    }

    private static async Task RejectAsync(Func<Task> run, string label)
    {
        try
        {
            await run();
        }
        catch (StudioXException e) when (e.Code is "AG32_INTERCONNECT" or "AG32_PIN_PLAN_STALE" or "AG32_SYSTEM_MODIFIED")

        {
            Check(true, label + " · " + e.Code);
            return;
        }
        throw new InvalidOperationException(label);
    }
}
