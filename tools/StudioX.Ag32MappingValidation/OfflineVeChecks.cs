using System.Runtime.InteropServices;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

internal static class OfflineVeChecks
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string target, nint security);

    internal static async Task RunAsync(string toolsets, string directory, string archive)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }
        var output = Path.GetFullPath(directory);
        if (Directory.Exists(output))
        {
            throw new IOException("Use a new output directory.");
        }
        Directory.CreateDirectory(output);
        var data = Path.Combine(output, "data");
        ToolWorkspace.Configure(data);
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        var root = Path.Combine(output, "中文工程 with spaces");
        await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "ve_check", root);
        var settings = (await ProjectService.ReadAsync(root)).PinMapping!;
        var catalog = new ToolsetCatalog(Path.GetFullPath(toolsets));
        var tools = await catalog.ResolveAsync(settings.ToolsetId, settings.ToolsetVersion, settings.CompilerId);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var pinCount = Ag32DeviceCatalog.Require("AG32VF303CCT6").PinCount;
        var plan = await Ag32PinPlanCatalog.ReadAsync(tools, settings.TargetDevice, pinCount, root, default);
        var cold = clock.Elapsed;
        if (!plan.Pins.Any(p => p.CanAssign && p.Number == 21))
        {
            throw new InvalidDataException("VE pin query");
        }
        var original = plan.Pins[20];
        plan.Pins[20] = original with
        {
            CanAssign = false
        };
        clock.Restart();
        var again = await Ag32PinPlanCatalog.ReadAsync(tools, settings.TargetDevice, pinCount, root, default);
        var warm = clock.Elapsed;
        if (again.Pins[20] != original || ReferenceEquals(plan.Functions, again.Functions))

        {
            throw new InvalidDataException("VE package data shared mutable arrays");
        }
        Console.WriteLine($"PASS package pin query {cold.TotalMilliseconds:F1} ms, repeat {warm.TotalMilliseconds:F3} ms");

        var run = Directory.CreateDirectory(Path.Combine(output, "转换 run")).FullName;
        var ve = Path.Combine(run, "pins.ve");
        var macro = Path.Combine(run, "analog_ip.vx");
        const string source = "HSECLK 8\nSYSCLK 200\nBUSCLK 100\nGPIO4_4 PIN_21\n";
        await File.WriteAllTextAsync(ve, source);
        var outside = Path.Combine(output, "not-an-ip.txt");
        await File.WriteAllTextAsync(outside, "separate input");
        if (!CreateHardLink(Path.Combine(run, "pins.hx"), outside, 0))
        {
            throw new System.ComponentModel.Win32Exception();
        }
        await ConvertAsync([], false, "pins.vx");
        if (await File.ReadAllTextAsync(outside) != "separate input")
        {
            throw new InvalidDataException("Wrote through a stale link");
        }
        await File.WriteAllBytesAsync(macro, Ag32PeripheralSupport.Resource("analog_ip.vx"));
        await ConvertAsync(["-m", "analog_ip.vx"], false, "pins.vx");
        if (!(await File.ReadAllTextAsync(Path.Combine(run, "pins.vx"))).Contains("module analog_ip("))

        {
            throw new InvalidDataException("Missing analog IP");
        }
        await ConvertAsync(["-s", "-m", "user_logic.v"], true, "pins.v", "user_logic.v");
        File.Delete(Path.Combine(run, "user_logic.v"));
        await ConvertAsync(["-s", "-m", "user_logic.v"], false, "pins.vx", "user_logic.v");
        if (await File.ReadAllTextAsync(ve) != source)
        {
            throw new InvalidDataException("VE source changed");
        }

        File.Delete(macro);
        if (!CreateHardLink(macro, outside, 0))
        {
            throw new System.ComponentModel.Win32Exception();
        }
        try
        {
            await Ag32VeConverter.RunAsync(tools, settings.TargetDevice, run, default, ["-m", "analog_ip.vx"]);
            throw new InvalidDataException("Accepted hard-linked IP input");
        }
        catch (StudioXException ex) when (ex.Code == "PATH_LINK")
        {
            Console.WriteLine("PASS hard-linked IP rejected");
        }
        finally
        {
            File.Delete(macro);
        }
        if (Directory.EnumerateFileSystemEntries(Path.Combine(data, "tool-sessions")).Any() ||
            Directory.EnumerateFileSystemEntries(run, ".ve-*").Any())

        {
            throw new InvalidDataException("VE session leak");
        }
        Console.WriteLine("PASS VE sessions reclaimed");

        async Task ConvertAsync(string[] arguments, bool native, params string[] names)
        {
            foreach (var name in names)
            {
                await File.WriteAllTextAsync(Path.Combine(run, name), "");
            }
            var result = await Ag32VeConverter.RunAsync(tools, settings.TargetDevice, run, default, arguments, native: native);
            if (!result.Success || names.Concat(["pins.hx", "pins.vex"]).Any(n => new FileInfo(Path.Combine(run, n)).Length == 0))

            {
                throw new InvalidDataException(result.StandardOutput + result.StandardError);
            }
            Console.WriteLine($"PASS VE {string.Join(" ", arguments)} -> {string.Join(", ", names)}");
        }
    }
}
