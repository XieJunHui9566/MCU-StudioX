namespace StudioX.EnvironmentReliabilityValidation;

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>用真实 HAL 模板验证配置、编译和子进程权限。所有输入均在本次新建目录，不接触硬件。</summary>
[SupportedOSPlatform("windows")]
internal static class FormalBuildChecks
{
    internal static async Task RunAsync(string runtime, string packArchive, string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("需要新的构建验证目录。");
        }
        using var activity = InstallationActivity.EnterApplication();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var token = deadline.Token;
        var data = Path.Combine(output, "data");
        ToolWorkspace.Configure(data);
        var pack = await new PackRepository(Path.Combine(data, "packs")).ImportAsync(packArchive, token);
        var project = Path.Combine(output, "中文 工程", "发光二极管");
        await new ProjectService().CreateAsync(pack, "STM32F103C8", "hal", "发光二极管", project);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var service = new BuildService(catalog, userDataDirectory: data);
        var manifest = await ProjectService.ReadAsync(project, token);
        var tools = await catalog.ResolveAsync(manifest.ToolsetId, manifest.ToolsetVersion, manifest.CompilerId, token);
        var build = Directory.CreateDirectory(Path.Combine(project, ".build")).FullName;
        var receipt = Path.Combine(build, "studiox-build-receipt.json");
        var elf = Path.Combine(build, "firmware.elf");
        var hex = Path.Combine(build, "firmware.hex");
        var main = Path.Combine(project, "src", "main.c");
        var include = Path.Combine(project, "src", "dependency.h");
        await File.WriteAllTextAsync(include, "/* tracked input */\n", token);
        await File.AppendAllTextAsync(main, "\n#include \"dependency.h\"\n", token);
        var cmake = Path.Combine(project, "CMakeLists.txt");
        var original = await File.ReadAllTextAsync(cmake, token);
        var outside = Directory.CreateDirectory(Path.Combine(output, "sibling")).FullName;
        var secret = Path.Combine(outside, "private.txt");
        var hidden = Path.Combine(project, ".env");
        await File.WriteAllTextAsync(secret, "private", token);
        await File.WriteAllTextAsync(hidden, "dummy", token);
        var watched = new[] { outside, secret, project, hidden, cmake, main, build };
        var rights = watched.ToDictionary(path => path, NetworkFileChecks.Rights);
        var toolFiles = new[] { tools.RootDirectory, tools.Tool("cmake"), tools.Tool("ninja"), tools.Tool("gcc") };
        var toolRights = toolFiles.ToDictionary(path => path, NetworkFileChecks.Rights);
        using var monitor = new FileSystemWatcher(tools.RootDirectory)
        {
            NotifyFilter = NotifyFilters.Security,
            IncludeSubdirectories = true
        };
        var changes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        monitor.Changed += (_, e) => changes.Enqueue(e.FullPath);
        monitor.Error += (_, e) => changes.Enqueue(e.GetException().Message);

        async Task BuildAsync(string phase, bool expectSuccess = true)
        {
            var timer = Stopwatch.StartNew();
            var report = await service.BuildAsync(project, cancellationToken: token);
            timer.Stop();
            await File.WriteAllTextAsync(Path.Combine(output, phase + ".log"), report.Log, token);
            if (report.Success != expectSuccess || File.Exists(receipt) != expectSuccess ||
                expectSuccess && (!File.Exists(elf) || !File.Exists(hex)) ||
                !expectSuccess && !report.Log.Contains("STUDIOX_EXPECTED_ERROR", StringComparison.Ordinal))

            {
                throw new InvalidOperationException($"Unexpected build or receipt at {phase}. " + report.Log);
            }
            foreach (var (path, acl) in rights)

            {
                if (NetworkFileChecks.Rights(path) != acl)

                {
                    throw new InvalidOperationException($"ACL changed after {phase}: {path}");
                }
            }
            foreach (var path in toolFiles)
            {
                var current = NetworkFileChecks.Rights(path);
                if (current == toolRights[path])
                {
                    continue;
                }
                if (phase != "clean" || !OnlyAddedReadAccess(toolRights[path], current))

                {
                    throw new InvalidOperationException($"Unexpected tool ACL after {phase}: {path}");
                }
                toolRights[path] = current;
            }
            if (changes.TryPeek(out var change))

            {
                throw new InvalidOperationException("Tool permissions rewritten after provisioning: " + change);
            }
            var sessions = Path.Combine(data, "tool-sessions");
            if (Directory.Exists(sessions) && Directory.EnumerateFileSystemEntries(sessions).Any())

            {
                throw new InvalidOperationException("Tool session left after " + phase);
            }
            Console.WriteLine($"PASS {phase} {timer.ElapsedMilliseconds} ms, expected receipt and ACLs, no tool sessions");
        }

        await BuildAsync("clean");
        monitor.EnableRaisingEvents = true;
        var linked = File.GetLastWriteTimeUtc(elf);
        var bytes = await File.ReadAllBytesAsync(hex, token);
        await BuildAsync("incremental");
        var incremental = await File.ReadAllBytesAsync(hex, token);
        if (File.GetLastWriteTimeUtc(elf) != linked || !bytes.SequenceEqual(incremental))

        {
            throw new InvalidOperationException("Unchanged firmware was relinked or changed.");
        }

        // 与真实项目脚本一样，从工程内启动解释器。仅在正对照中允许访问新建的外部文件和本机监听器。
        var probe = Directory.CreateDirectory(Path.Combine(project, "probe")).FullName;
        foreach (var file in Directory.EnumerateFiles(PathBoundary.Resolve(runtime, "stc-isp")))

        {
            File.Copy(file, PathBoundary.Resolve(probe, Path.GetFileName(file)));
        }
        var script = Path.Combine(probe, "probe.py");
        var input = Path.Combine(probe, "input.txt");
        await File.WriteAllTextAsync(script, NetworkFileChecks.Probe +
            "\nif not control:\n    denied(os.path.join(os.path.dirname(__file__), '..', '.env'), 'rb')\n", token);
        await File.WriteAllTextAsync(input, "input", token);
        rights.Add(probe, NetworkFileChecks.Rights(probe));
        rights.Add(script, NetworkFileChecks.Rights(script));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(4);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        var control = await new ProcessRunner().RunAsync(new(Path.Combine(probe, "python.exe"),
            ["-I", "-B", script, input, secret, build, port, "control"], probe, TimeSpan.FromSeconds(30))
        {
            WriteDirectories = []
        }, token);
        if (!control.Success || !listener.Pending())

        {
            throw new InvalidOperationException("Loopback or file positive control failed. " + control.StandardError);
        }
        using (var peer = await listener.AcceptTcpClientAsync(token))

        {
            if (peer.Client.RemoteEndPoint is not IPEndPoint ep || !IPAddress.IsLoopback(ep.Address))

            {
                throw new InvalidOperationException("Unexpected control peer.");
            }
        }
        Console.WriteLine("PASS same probe reads fixture and reaches local TCP listener outside AppContainer");

        // 两次探针都在 .build 运行，使用相对参数避免把中文路径交给命令解释器重新编码。
        var args = $"-I -B ../probe/probe.py ../probe/input.txt ../../../sibling/private.txt . {port}";
        await File.AppendAllTextAsync(cmake, "\n" + $$"""
            execute_process(COMMAND "${CMAKE_SOURCE_DIR}/probe/python.exe" {{args}} configure
                WORKING_DIRECTORY "${CMAKE_BINARY_DIR}" COMMAND_ERROR_IS_FATAL ANY)
            add_custom_target(studiox_boundary ALL COMMAND ../probe/python.exe {{args}} ninja
                WORKING_DIRECTORY "${CMAKE_BINARY_DIR}" VERBATIM)
            """ + "\n", token);
        await BuildAsync("boundary");
        if (listener.Pending() || File.ReadAllText(secret) != "private" || File.ReadAllText(hidden) != "dummy" ||
            Directory.EnumerateFileSystemEntries(outside).Count() != 1)

        {
            throw new InvalidOperationException("External file or network boundary changed.");
        }
        foreach (var mode in new[] { "configure", "ninja" })
        {
            var message = await File.ReadAllTextAsync(Path.Combine(build, mode + ".txt"), token);
            if (!message.StartsWith(mode + " denied ", StringComparison.Ordinal))

            {
                throw new InvalidOperationException("Missing boundary result at " + mode);
            }
            Console.WriteLine("PASS " + message);
        }
        await File.WriteAllTextAsync(cmake, original, token);
        // 只改头文件，确认中文父路径下的 .d 依赖没有因编码转换而消失。
        await File.AppendAllTextAsync(include, "\n#error STUDIOX_EXPECTED_ERROR\n", token);
        await BuildAsync("error", expectSuccess: false);
    }

    private static bool OnlyAddedReadAccess(string before, string after)
    {
        // 首次运行只允许为工具树增加一个只读执行 capability；其余 ACE、所有者和组必须保持原样。
        var descriptor = new RawSecurityDescriptor(after);
        if (descriptor.DiscretionaryAcl is not { } acl)
        {
            return false;
        }
        const int allowed = (int)(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize);
        for (var i = 0; i < acl.Count; i++)
        {
            if (acl[i] is not CommonAce { AceType: AceType.AccessAllowed } ace ||
                !ace.SecurityIdentifier.Value.StartsWith("S-1-15-3-1024-", StringComparison.Ordinal) ||
                (ace.AccessMask & ~allowed) != 0)
            {
                continue;
            }
            acl.RemoveAce(i);
            return descriptor.GetSddlForm(AccessControlSections.All) == before;
        }
        return false;
    }
}
