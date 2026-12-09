using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

internal static class SeriesDownloadChecks
{
    public static async Task<int> RunAsync(string packDirectory, string runtime, string output)
    {
        output = Path.GetFullPath(output);
        if (Directory.Exists(output))
        {
            throw new InvalidOperationException("Choose a new output directory.");
        }
        Directory.CreateDirectory(output);
        var repo = new PackRepository(Path.Combine(output, "packs"));
        var catalog = new ToolsetCatalog(Path.Combine(Path.GetFullPath(runtime), "toolsets"));
        var downloads = new OpenOcdService(catalog);
        var tools = await catalog.ResolveAsync("agm.agrv", "1.0.0", "agrv-gcc-11.1.0");
        var models = new HashSet<string>(StringComparer.Ordinal);
        foreach (var archive in Directory.EnumerateFiles(packDirectory, "*.mcupack").Order())
        {
            var pack = await repo.ImportAsync(archive);
            foreach (var device in pack.Manifest.Devices)
            {
                var profile = Ag32DeviceCatalog.Require(device.Id);
                var project = Path.Combine(output, profile.DeviceId);
                var manifest = await new ProjectService().CreateAsync(pack, device.Id, "minimal", "DownloadCheck", project);
                Check(manifest.PinMapping?.TargetDevice == profile.TargetDevice, "Project mapping target must match its package");
                var configuration = await downloads.ConfigurationAsync(project) ?? throw new InvalidOperationException("Missing download configuration");
                var applicationBytes = profile.ApplicationFlashBytes!.Value;
                var address = profile.LogicImageAddress!.Value;
                DownloadImageSnapshot[] images =
                [
                    new(new("mcu.bin", "bin", "", applicationBytes, profile.FlashOrigin, "application"), Path.Combine(project, "mcu.bin"), applicationBytes),
                    new(new("ve.bin", "bin", "", profile.LogicReserveBytes, address, "pin-mapping"), Path.Combine(project, "ve.bin"), profile.LogicReserveBytes)
                ];
                foreach (var probe in new[] { "cmsis-dap", "jlink" })
                {
                    var options = new DownloadOptions(probe, 1000);
                    var args = OpenOcdService.CreatePinMappingArguments(project, configuration, options, tools, images);
                    var command = args[^1];
                    Check(command.IndexOf("studiox_check_target", StringComparison.Ordinal) < command.IndexOf("flash write_image", StringComparison.Ordinal) &&
                        command.Contains($"0x{address:x8} bin", StringComparison.Ordinal) &&
                        !command.Contains("options_write", StringComparison.Ordinal) && !command.Contains("mass_erase", StringComparison.Ordinal),
                        "Qualified dual-image command must guard the correct partition before writing");
                    var script = args.Single(arg => arg.Contains("proc studiox_check_target", StringComparison.Ordinal));
                    var single = OpenOcdService.CreateArguments(project, configuration, options, tools, images[0].Path);
                    Check(single.Contains(script), "MCU-only plans must use the same qualified guard");
                    await CheckTargetWithOpenOcdAsync(project, tools, probe, script, profile);
                }
                Reject(() => OpenOcdService.CreatePinMappingArguments(project, configuration, configuration.Options, tools,
                    [images[0] with { Preview = images[0].Preview with { Bytes = applicationBytes + 1L }, VerificationBytes = applicationBytes + 1UL }, images[1]]),
                    "AG32_MAPPING_LAYOUT");
                Reject(() => OpenOcdService.CreatePinMappingArguments(project, configuration, configuration.Options, tools,
                    [images[0], images[1] with { Preview = images[1].Preview with { Address = address - 1 } }]), "AG32_MAPPING_LAYOUT");
                var target = Path.Combine(project, "device", configuration.OpenOcd.TargetScript);
                var original = await File.ReadAllBytesAsync(target);
                try
                {
                    await File.AppendAllTextAsync(target, "\nproc studiox_check_target {} {}\n");
                    Reject(() => OpenOcdService.CreateArguments(project, configuration, configuration.Options, tools, images[0].Path), "AG32_MAPPING_CONFIG");
                }
                finally
                {
                    await File.WriteAllBytesAsync(target, original);
                }
                models.Add(device.Id);
                Console.WriteLine($"PASS {device.Id} {applicationBytes / 1024} KiB application, mapping at 0x{address:x8}, DAP and J-Link offline");

                if (device.Id == "AG32VF407VGT6")
                {
                    await File.WriteAllTextAsync(Path.Combine(project, "logic", "pins.ve"), "SYSCLK 200\nBUSCLK 100\nHSECLK 8\nGPIO4_4 PIN_2\n");
                    var report = await new BuildService(catalog).BuildAsync(project);
                    await File.WriteAllTextAsync(Path.Combine(output, "vf407v-build.log"), report.Log);
                    Check(report.Success, "VF407V MCU and VE must compile from its existing device pack");
                    var preview = await downloads.PreviewAsync(project, configuration.Options);
                    var plan = await downloads.PrepareAsync(project, configuration.Options);
                    Check(preview.Images.Count == 2 && preview.Images[1].Address == address && plan.Images[1].Preview.Address == address &&
                        plan.Arguments[^1].Contains($"0x{address:x8} bin", StringComparison.Ordinal), "VF407V normal download must use the actual mapping address");
                    Console.WriteLine("PASS AG32VF407VGT6 real MCU and VE build, download preview and prepared snapshots");
                }
            }
        }
        Check(models.SetEquals(Ag32DeviceCatalog.All.Select(profile => profile.DeviceId)), "Every supported AG32 model needs coverage");
        await File.WriteAllLinesAsync(Path.Combine(output, "result.txt"), models.Order().Prepend("PASS — all AG32 download plans; offline"));
        return 0;
    }

    private static async Task CheckTargetWithOpenOcdAsync(string project, ResolvedToolset tools, string probe, string guard, Ag32DeviceProfile profile)
    {
        var fixture = FormattableString.Invariant($$"""
            if {[llength [info commands read_memory]]} { rename read_memory real_read_memory }
            if {[llength [info commands agrv]]} { rename agrv real_agrv }
            if {[llength [info commands flash]]} { rename flash real_flash }
            set chip 0x40200001
            set capacity {{profile.FlashBytes}}
            set address {{profile.LogicImageAddress}}
            set inverse [expr {0xffffffff ^ $address}]
            set protection off
            proc read_memory {register width count} {
                if {$register == 0x03000100} { return [list $::chip] }
                if {$register == 0x81000030} { return [list $::address $::inverse] }
                error "Unexpected memory access"
            }
            proc agrv {sub} {
                if {$sub ne "options_read"} { error "Unexpected options operation" }
                return "read protection: $::protection"
            }
            proc flash {sub args} {
                if {$sub eq "probe"} { return }
                if {$sub eq "list"} { return [list [list base 0x80000000 size $::capacity]] }
                error "Unexpected flash operation"
            }
            proc reject_guard {expected} {
                if {![catch {studiox_check_target} message] || [string first $expected $message] < 0} {error "Expected rejection: $expected"}
            }
            studiox_check_target
            set chip 0
            reject_guard "device ID"
            set chip 0x40200001
            set capacity 0
            reject_guard "physical Flash"
            set capacity {{profile.FlashBytes}}
            set inverse 0
            reject_guard "logic layout differs"
            set inverse [expr {0xffffffff ^ $address}]
            set protection on
            reject_guard "read protection enabled"
            echo STUDIOX_AG32_SERIES_OFFLINE_OK
            shutdown
            """);
        var result = await new ProcessRunner().RunAsync(new(tools.Tool("openocd"),
            ["-s", tools.ResourceDirectory("openocdScripts"), "-c", "noinit", "-f", $"interface/{probe}.cfg", "-c", "transport select swd", "-c", guard, "-c", fixture],
            project, TimeSpan.FromSeconds(12)));
        Check(result.Success && (result.StandardOutput + result.StandardError).Contains("STUDIOX_AG32_SERIES_OFFLINE_OK", StringComparison.Ordinal),
            $"OpenOCD rejected {profile.DeviceId} {probe} fixture: {result.StandardOutput}\n{result.StandardError}");
    }

    private static void Reject(Action action, string expectedCode)
    {
        try
        {
            action();
        }
        catch (StudioXException exception) when (exception.Code == expectedCode)
        {
            return;
        }
        throw new InvalidOperationException("Expected " + expectedCode);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
