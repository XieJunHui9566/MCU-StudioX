using System.Text;
using System.Text.Json;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>离线使用 Jim Tcl 执行真实的身份检查，不把含 init、复位或写入的命令交给 OpenOCD。</summary>
internal static class DapChecks
{
    private sealed record Target(string Pack, string Device, string Driver, string Core, uint Flash, uint Ram, uint Identity, bool Shared);
    private sealed record Case(Target Target, DownloadConfiguration Config);

    public static async Task RunAsync(string runtime, string packs, string output, bool build, string[] selected)
    {
        if (Directory.Exists(output) || build != (selected.Length > 0))
        {
            throw new ArgumentException("需要新建结果目录。仅 --dap-build 后指定要编译的准确型号。");
        }
        Directory.CreateDirectory(output);
        var data = Path.Combine(output, "data");
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var installed = await new PackRepository(packs).ListCatalogAsync();
        if (build)
        {
            foreach (var model in selected)
            {
                var pack = installed.Single(p => p.Manifest.Devices.Any(d => d.Id == model));
                await BuildAsync(await PackRepository.VerifyAsync(pack), model, output, data, catalog);
            }
            return;
        }
        using var stream = typeof(OpenOcdService).Assembly.GetManifestResourceStream("StudioX.Engine.Resources.dap-targets.json")!;
        var targets = JsonSerializer.Deserialize<Target[]>(stream, JsonStore.Options)!.ToDictionary(p => (p.Pack, p.Device));
        var cases = new List<Case>();
        var existing = 0;
        var missing = 0;
        foreach (var pack in installed)
        {
            var id = pack.Manifest.Id;
            foreach (var device in pack.Manifest.Devices.Where(d => d.ToolsetId == "arm.gnu"))
            {
                var config = OpenOcdService.ResolvePackConfiguration(id, device);
                if (device.OpenOcd is { Probes.Count: > 0 } original)
                {
                    Check(config is { TargetScriptText: null } && config.OpenOcd.Probes.Select(p => p.Id).SequenceEqual(original.Probes.Select(p => p.Id)), device.Id);
                    existing++;
                    continue;
                }
                if (!targets.TryGetValue((id, device.Id), out var target))
                {
                    Check(config is null, device.Id);
                    missing++;
                    continue;
                }
                Check(config is { Options.ProbeId: "cmsis-dap", TargetScriptText: not null, OpenOcd.Probes.Count: 1 } &&
                    config.OpenOcd.Probes[0].Transport == "swd" && DebugTargetProfile.Find(config.Device) is null, device.Id);
                Check(OpenOcdService.ResolvePackConfiguration("other", device) is null &&
                    OpenOcdService.ResolvePackConfiguration(id, device with { Id = device.Id + "_other" }) is null &&
                    OpenOcdService.ResolvePackConfiguration(id, device with { FlashBytes = device.FlashBytes + 1024 }) is null &&
                    OpenOcdService.ResolvePackConfiguration(id, device with { FlashOrigin = device.FlashOrigin + 4 }) is null &&
                    OpenOcdService.ResolvePackConfiguration(id, device with { RamBytes = device.RamBytes + 4 }) is null &&
                    OpenOcdService.ResolvePackConfiguration(id, device with { CpuFlags = [] }) is null &&
                    OpenOcdService.ResolvePackConfiguration(id, device with { ToolsetVersion = "0.0.0" }) is null &&
                    OpenOcdService.ResolvePackConfiguration(id, device with { OpenOcd = new("none.cfg", []) }) is null, "incorrect fallback " + device.Id);
                cases.Add(new(target, config!));
            }
        }
        Check(cases.Select(c => c.Target).Distinct().Count() == targets.Count, "Install exact catalog inputs for the exhaustive check.");
        var tools = await catalog.ResolveAsync("arm.gnu", "1.0.0", "arm-gnu-15.2.rel1");
        foreach (var group in cases.GroupBy(c => c.Config.TargetScriptText!.Split("proc studiox_read")[0]))
        {
            var example = group.First();
            var name = example.Target.Driver + "-" + Math.Min(2048u, example.Target.Ram);
            var mock = new StringBuilder("""
                array set bank [lindex [flash list] 0]
                if {![info exists bank(size)] || ![info exists bank(base)]} {error "bank metadata unavailable"}
                proc read_memory {address width count} {
                    global mock
                    if {$count != 1} {error "read count"}
                    return [list $mock($address,$width)]
                }
                proc expect_rejection {marker} {
                    if {![catch {studiox_check_target} detail] || [string first $marker $detail] < 0} {
                        error "missing rejection $marker: $detail"
                    }
                }
                """).AppendLine();
            foreach (var item in group)
            {
                var script = item.Config.TargetScriptText!;
                mock.AppendLine(script[script.IndexOf("proc studiox_read", StringComparison.Ordinal)..]);
                mock.AppendLine("proc studiox_flash_bank {} {global base size; return [list base $base size $size]}");
                AddReadings(mock, item);
            }
            mock.AppendLine("echo STUDIOX_DAP_OFFLINE_OK");
            var path = Path.Combine(output, name + ".tcl");
            await File.WriteAllTextAsync(path, mock.ToString());
            var args = OpenOcdService.CreateArguments(output, example.Config, example.Config.Options, tools, "not-used.bin");
            Check(args[^2] == "-c" && args[^1].StartsWith("init; reset halt; studiox_check_target; echo [flash write_image erase ", StringComparison.Ordinal), "write order");
            var result = await new ProcessRunner().RunAsync(new(tools.Tool("openocd"), ["-c", "noinit", .. args[..^2], "-f", path, "-c", "shutdown"],
                output, TimeSpan.FromSeconds(25), ToolsetEnvironment.Create(tools))
            {
                WriteDirectories = []
            });
            var log = result.StandardOutput + result.StandardError;
            await File.WriteAllTextAsync(Path.Combine(output, name + ".log"), log);
            Check(result.Success && log.Contains("STUDIOX_DAP_OFFLINE_OK", StringComparison.Ordinal), name + "\n" + log);
            Console.WriteLine($"PASS {name} {group.Count()}");
        }
        await JsonStore.WriteAsync(Path.Combine(output, "result.json"), new
        {
            existing,
            missing,
            added = cases.Count,
            hardware = false
        });
        Console.WriteLine($"PASS {existing} existing, {cases.Count} additional, {missing} unavailable");
    }

    private static void AddReadings(StringBuilder tcl, Case item)
    {
        var p = item.Target;
        var core = p.Core switch
        {
            "m0" => 0xc20,
            "m0plus" => 0xc60,
            "m3" => 0xc23,
            "m4" => 0xc24,
            "m23" => 0xd20,
            _ => 0
        };
        var registers = new Dictionary<string, uint> { ["0xe000ed00,32"] = (uint)(core << 4) };
        switch (p.Driver)
        {
            case "numicro":
                registers[p.Core == "m4" ? "0x40000000,32" : "0x50000000,32"] = p.Identity;
                if (p.Shared)
                {
                    registers[p.Core == "m4" ? "0x4000c014,32" : "0x5000c014,32"] = p.Flash;
                }
                break;
            case "gd32":
                registers[p.Core == "m23" ? "0x40015800,32" : "0xe0042000,32"] = p.Identity;
                registers[p.Core == "m4" ? "0x1ffff7cc,16" : "0x1ffff7e0,16"] = p.Flash / 1024;
                break;
            case "nrf52":
                registers["0x10000100,32"] = p.Identity;
                registers["0x1000010c,32"] = p.Ram / 1024;
                registers["0x10000110,32"] = p.Flash / 1024;
                break;
            default:
                registers["0x41002018,32"] = p.Identity | 0x2300;
                registers["0x41004008,32"] = p.Driver == "samd21" ? 0x30000 | p.Flash / 64 : 0x60000 | p.Flash / 512;
                break;
        }
        tcl.AppendLine($"set base {item.Config.Device.FlashOrigin}; set size {p.Flash}; array unset mock");
        foreach (var (addr, value) in registers)
        {
            tcl.AppendLine($"set mock({addr}) {value}");
        }
        tcl.AppendLine("studiox_check_target");
        foreach (var (addr, value) in registers)
        {
            var data = addr.EndsWith("c014,32", StringComparison.Ordinal);
            var wrong = data ? value - 512 : addr == "0xe000ed00,32" ? value ^ 16 : value ^ 1;
            var marker = data ? "STUDIOX_DATA_FLASH" : "STUDIOX_TARGET_MISMATCH";
            tcl.AppendLine($"set mock({addr}) {wrong}; expect_rejection {marker}; set mock({addr}) {value}");
        }
        tcl.AppendLine("incr size; expect_rejection STUDIOX_TARGET_MISMATCH; incr size -1; incr base; expect_rejection STUDIOX_TARGET_MISMATCH");
        tcl.AppendLine("unset mock(0xe000ed00,32); expect_rejection STUDIOX_TARGET_READ");
    }

    private static async Task BuildAsync(InstalledPack pack, string model, string output, string data, ToolsetCatalog catalog)
    {
        var device = pack.Manifest.Devices.Single(d => d.Id == model);
        var root = Path.Combine(output, model);
        await new ProjectService().CreateAsync(pack, model, device.Templates.First().Id, "dap_check", root);
        var downloads = new OpenOcdService(catalog);
        _ = await downloads.ConfigurationAsync(root) ?? throw new InvalidOperationException(model);
        var options = new DownloadOptions("cmsis-dap", 400, "TEST-123");
        await downloads.SaveOptionsAsync(root, options);
        Check((await downloads.ConfigurationAsync(root))?.Options == options, "option persistence");
        var build = await new BuildService(catalog, userDataDirectory: data).BuildAsync(root);
        Check(build.Success, build.Log);
        var preview = await downloads.PreviewAsync(root, options);
        var plan = await downloads.PrepareAsync(root, options);
        Check(plan.Configuration.Device.Id == model &&
            plan.Arguments.Contains("adapter serial \"TEST-123\"") && plan.Arguments.Contains("transport select swd") &&
            plan.Arguments.Contains("adapter speed 400") && preview.Sha256.Length == 64 && plan.ImageByteCount > 0, model);
        Console.WriteLine($"PASS {model} {plan.ImageByteCount} {preview.Sha256}");
    }

    private static void Check(bool ok, string detail)
    {
        if (!ok)
        {
            throw new InvalidOperationException(detail);
        }
    }
}
