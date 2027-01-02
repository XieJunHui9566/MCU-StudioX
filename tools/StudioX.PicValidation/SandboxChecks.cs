namespace StudioX.PicValidation;

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using StudioX.Application;
using StudioX.EnvironmentReliabilityValidation;
using StudioX.Foundation;

/// <summary>只使用新建 PIC 工程、本机回环监听器及合成文件，验证实际配置和编译子进程。</summary>
[SupportedOSPlatform("windows")]
internal static class SandboxChecks
{
    internal static async Task RunAsync(string output, string runtime, string archive)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("Use a new PIC sandbox evidence directory.");
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        var data = Path.Combine(output, "data");
        ToolWorkspace.Configure(data);
        await using var services = new WorkbenchService(runtime, data);
        var pack = await services.Packs.ImportAsync(archive);
        var project = Path.Combine(output, "PIC 中文工程");
        await services.Projects.CreateAsync(pack, "PIC16F877A", "xc8-basic", "PicBoundary", project);
        var probe = Directory.CreateDirectory(Path.Combine(project, "probe")).FullName;
        foreach (var file in Directory.EnumerateFiles(PathBoundary.Resolve(runtime, "stc-isp")))

        {
            File.Copy(file, PathBoundary.Resolve(probe, Path.GetFileName(file)));
        }
        var script = Path.Combine(probe, "probe.py");
        var source = Path.Combine(probe, "input.txt");
        var secret = Path.Combine(output, "private.txt");
        await File.WriteAllTextAsync(script, NetworkFileChecks.Probe + "\n" + """
            if not control:
                denied(os.path.join(os.path.dirname(__file__), '..', '.env'), 'rb')
                denied(os.environ['STUDIOX_PIC_DRIVER'], 'r+b')
                with open(os.path.join(build, mode + '.txt')) as f:
                    print(f.read())
            """ + "\n", token);
        await File.WriteAllTextAsync(source, "input", token);
        await File.WriteAllTextAsync(secret, "private", token);
        await File.WriteAllTextAsync(Path.Combine(project, ".env"), "dummy", token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(4);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        var control = await new ProcessRunner().RunAsync(new(Path.Combine(probe, "python.exe"),
            ["-I", "-B", script, source, secret, probe, port, "control"], probe, TimeSpan.FromSeconds(30))
        {
            WriteDirectories = []
        }, token);
        if (!control.Success || !listener.Pending())

        {
            throw new InvalidOperationException("Control probe failed. " + control.StandardError);
        }
        using (await listener.AcceptTcpClientAsync(token))
        {
        }
        Console.WriteLine("PASS control reads sibling and reaches test loopback listener");

        var args = $"-I -B ../../probe/probe.py ../../probe/input.txt \"{secret.Replace('\\', '/')}\" . {port}";
        await File.AppendAllTextAsync(Path.Combine(project, "CMakeLists.txt"), "\n" + $$"""
            execute_process(COMMAND "${CMAKE_SOURCE_DIR}/probe/python.exe" {{args}} configure
                WORKING_DIRECTORY "${CMAKE_BINARY_DIR}" COMMAND_ERROR_IS_FATAL ANY)
            add_custom_target(studiox_boundary ALL COMMAND ../../probe/python.exe {{args}} ninja
                WORKING_DIRECTORY "${CMAKE_BINARY_DIR}" VERBATIM)
            """ + "\n", token);
        var before = DriveInfo.GetDrives().Select(d => d.Name).ToArray();
        var report = await services.Builds.BuildAsync(project, cancellationToken: token);
        await File.WriteAllTextAsync(Path.Combine(output, "sandbox-build.log"), report.Log, token);
        if (!report.Success || listener.Pending() || await File.ReadAllTextAsync(secret, token) != "private" ||
            !DriveInfo.GetDrives().Select(d => d.Name).SequenceEqual(before) ||
            Directory.EnumerateFileSystemEntries(Path.Combine(data, "tool-sessions")).Any())

        {
            throw new InvalidOperationException("Unexpected PIC build, boundary or cleanup result. " + report.Log);
        }
        foreach (var mode in new[] { "configure", "ninja" })
        {
            var result = report.Log.Split('\n').Single(line => line.Contains(mode + " denied sibling", StringComparison.Ordinal));
            Console.WriteLine("PASS " + result.Trim());
        }
        Console.WriteLine("PASS real XC8 build, unchanged drive list and no residual sessions");
    }
}
