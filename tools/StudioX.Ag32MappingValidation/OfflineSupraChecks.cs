using System.Net;
using System.Net.Sockets;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

internal static class OfflineSupraChecks
{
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
        var data = Path.Combine(output, "data");
        ToolWorkspace.Configure(data);
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        var root = Path.Combine(output, "中文工程 with spaces");
        await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "supra_check", root);
        var settings = (await ProjectService.ReadAsync(root)).PinMapping!;
        var catalog = new ToolsetCatalog(Path.GetFullPath(toolsets), data);
        var tools = await catalog.ResolveAsync(settings.ToolsetId, settings.ToolsetVersion, settings.CompilerId);
        var service = new Ag32PinMappingBuildService(catalog);
        var run = Directory.CreateDirectory(Path.Combine(root, "staging")).FullName;
        foreach (var name in new[] { "pins.vex", "pins.vqm", "studiox-gpio.asf", "studiox-clocks.sdc" })

        {
            await File.WriteAllTextAsync(Path.Combine(run, name), "allowed");
        }
        var outside = Path.Combine(output, "outside.txt");
        await File.WriteAllTextAsync(outside, "private");
        var pathArgument = "{" + outside.Replace('\\', '/') + "}";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using (var control = new TcpClient())
        {
            await control.ConnectAsync(IPAddress.Loopback, port);
            using var accepted = await listener.AcceptTcpClientAsync();
        }

        // 用同一个厂商运行时连续执行两个测试种子。禁止读取工程旁的文件和修改许可树。
        // 不生成位流，已有的同名产物不能使本轮通过。
        await File.WriteAllTextAsync(Path.Combine(run, "pins.bin"), "stale");
        await File.WriteAllTextAsync(Path.Combine(run, "route.tcl"), $$"""
            set src [open pins.vex r]
            if {[read $src] ne "allowed"} {exit 1}
            close $src
            if {![catch {open [file join $::env(ALTA_HOME) probe.txt] w}]} {exit 2}
            set outside {{pathArgument}}
            if {![catch {open $outside r}]} {exit 3}
            if {![llength [info commands socket]]} {exit 4}
            if {![catch {socket 127.0.0.1 {{port}}}]} {exit 5}
            if {[file exists previous.txt]} {exit 6}
            close [open previous.txt w]
            puts "SUPRA_SANDBOX_OK"
            exit
            """);
        using (var session = await service.PreparePrivateRuntimeAsync(tools, default))
        {
            for (var i = 0; i < 2; i++)
            {
                var result = await session.RunAsync(new(tools.Tool("supra"), ["-L", "supra.log", "-F", "route.tcl"],
                    run, TimeSpan.FromSeconds(30)), default, native: true);
                if (!result.StandardOutput.Contains("SUPRA_SANDBOX_OK", StringComparison.Ordinal) || listener.Pending() ||
                    result.Success || !result.StandardError.Contains("pins.bin", StringComparison.Ordinal))

                {
                    throw new InvalidDataException($"Probe {i}, exit={result.ExitCode}: {result.StandardError}");
                }
            }
        }
        if (File.Exists(Path.Combine(run, "previous.txt")) || await File.ReadAllTextAsync(outside) != "private" ||
            Directory.EnumerateFileSystemEntries(Path.Combine(data, "tool-sessions")).Any())

        {
            throw new InvalidDataException("Supra staged files were published or not cleaned up.");
        }
        Console.WriteLine("PASS Supra offline, two independent seeds, protected files, loopback, missing outputs, cleanup");
    }
}
