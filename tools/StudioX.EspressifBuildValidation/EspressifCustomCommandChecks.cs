using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>不加载 Python 审计脚本，验证正式自定义命令入口及其子进程的 Windows 权限。</summary>
internal static class EspressifCustomCommandChecks
{
    internal static async Task<int> RunAsync(string runtime, string output)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows ESP custom commands only.");
        }
        if (Path.Exists(output))
        {
            throw new IOException("Use a new output directory.");
        }
        var data = Directory.CreateDirectory(Path.Combine(output, "data")).FullName;
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        using var guard = BuildNinja.OpenEspGuard(data);
        const string id = "espressif.idf";
        var versions = Directory.EnumerateDirectories(PathBoundary.Resolve(catalog.RootDirectory, id))
            .Where(path => File.Exists(Path.Combine(path, "toolset.json"))).Order(StringComparer.Ordinal).ToArray();
        if (versions.Length == 0)
        {
            throw new InvalidOperationException("No installed component for " + id);
        }
        foreach (var path in versions)
        {
            using var lease = ToolUsageLease.Acquire(path);
            var tools = await catalog.ResolveAsync(id, Path.GetFileName(path), "esp-idf", timeout.Token);
            var sdk = new EspressifProjectSettings(tools.Manifest.Purpose!, "esp32c3",
                EspressifSdkIdentity.DeclaredVersion(tools.Manifest));
            var fixture = PathBoundary.Resolve(output, id + "/" + tools.Manifest.Version);
            await CheckAsync(fixture, guard.Name, tools, sdk, timeout.Token);
            var sessions = Path.Combine(data, "tool-sessions");
            if (Directory.Exists(sessions) && Directory.EnumerateFileSystemEntries(sessions).Any())

            {
                throw new InvalidOperationException("Residual tool session after " + id);
            }
            Console.WriteLine($"PASS {id} {tools.Manifest.Version} custom command and child, no tool sessions");
        }
        return 0;
    }

    [SupportedOSPlatform("windows")]
    private static async Task CheckAsync(string fixture, string guard, ResolvedToolset tools,
        EspressifProjectSettings sdk, CancellationToken token)
    {
        var project = Directory.CreateDirectory(Path.Combine(fixture, "project")).FullName;
        var build = Directory.CreateDirectory(Path.Combine(project, ".build")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(fixture, "project-other")).FullName;
        var outside = Path.Combine(sibling, "outside.txt");
        var script = Path.Combine(project, "custom command.py");
        await File.WriteAllTextAsync(script, Probe, token);
        await File.WriteAllTextAsync(Path.Combine(project, "allowed.txt"), "inside", token);
        await File.WriteAllTextAsync(outside, "outside", token);
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var tcpPort = ((IPEndPoint)tcp.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        var udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port.ToString(CultureInfo.InvariantCulture);
        var python = EspressifNativePath.ForExecutable(tools.Tool("python"));
        var environment = await EspressifBuildEnvironment.CreateAsync(project, tools, sdk, token);

        // 对照组使用同一解释器、工作目录、测试文件和端口。隔离前后都要求收到真实载荷。
        await RunAsync("before", environment, false);
        using (var sandbox = new WindowsBuildSandbox(guard, guard, project, build, [tools.RootDirectory], [], token,
                   nativeCompiler: false, customCommands: true))
        {
            var isolated = new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase);
            await using var broker = new EspressifCommandBroker(sandbox, guard, build, isolated, token);
            await RunAsync("isolated", isolated, true);
        }
        await RunAsync("after", environment, false);
        if (await File.ReadAllTextAsync(outside, token) != "outside")

        {
            throw new InvalidOperationException("Outside fixture was modified.");
        }

        async Task RunAsync(string mode, Dictionary<string, string> variables, bool restricted)
        {
            string[] arguments = ["-s", "-S", "-B", script, mode, "parent", outside, tcpPort, udpPort];
            var result = await new ProcessRunner().RunAsync(new(restricted ? guard : python,
                restricted ? ["--custom", python, .. arguments] : arguments, build, TimeSpan.FromSeconds(60),
                variables, RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
            {
                WriteDirectories = [project]
            }, token);
            var text = result.StandardOutput + Environment.NewLine + result.StandardError;
            await File.WriteAllTextAsync(Path.Combine(fixture, mode + ".log"), text, token);
            Console.WriteLine(text);
            if (!result.Success || result.OutputTruncated)

            {
                throw new InvalidOperationException($"ESP {mode} failed, exit={result.ExitCode}, timeout={result.TimedOut}.");
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            foreach (var role in new[] { "parent", "child" })
            {
                var marker = mode + "-" + role;
                if (!result.StandardOutput.Contains("PASS " + marker + " ", StringComparison.Ordinal) ||
                    await File.ReadAllTextAsync(Path.Combine(build, marker + ".txt"), token) != marker)

                {
                    throw new InvalidOperationException("Missing custom command proof for " + marker);
                }
                if (restricted)
                {
                    continue;
                }
                using var client = await tcp.AcceptTcpClientAsync(deadline.Token);
                var packet = await udp.ReceiveAsync(deadline.Token);
                var payload = Encoding.ASCII.GetBytes(marker);
                var received = new byte[payload.Length];
                await client.GetStream().ReadExactlyAsync(received, deadline.Token);
                if (!received.AsSpan().SequenceEqual(payload) || !packet.Buffer.AsSpan().SequenceEqual(payload))

                {
                    throw new InvalidOperationException("Unexpected loopback payload for " + marker);
                }
            }
            // UDP 的 sendto 成功仅表示数据交给了本机协议栈。核实回环端没有收到包，
            // 后续对照还会检查载荷，识别迟到的数据。
            if (restricted)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), token);
            }
            if (tcp.Pending() || udp.Available != 0)

            {
                throw new InvalidOperationException("Unexpected loopback traffic during " + mode);
            }
        }
    }

    private const string Probe = """
        import ctypes, errno, os, socket, subprocess, sys
        mode, role, outside, tcp, udp = sys.argv[1:]
        restricted = mode == "isolated"
        marker = mode + "-" + role
        assert not getattr(sys.modules.get("sitecustomize"), "_studiox_offline", False)
        assert "STUDIOX_CUSTOM_PIPE" not in os.environ
        # GetCurrentProcessToken 与 TokenIsAppContainer，直接检查 Python 自身和继承的子进程。
        value, size = ctypes.c_uint(), ctypes.c_uint()
        if not ctypes.windll.advapi32.GetTokenInformation(ctypes.c_void_p(-4), 29,
                ctypes.byref(value), ctypes.sizeof(value), ctypes.byref(size)):
            raise ctypes.WinError()
        assert bool(value.value) == restricted
        with open("../allowed.txt") as f:
            assert f.read() == "inside"
        with open(os.path.join(os.environ["IDF_PATH"], "version.txt")) as f:
            assert f.read().strip()
        with open(marker + ".txt", "w") as f:
            f.write(marker)

        def read(path):
            with open(path) as f:
                assert f.read() == "outside"
        def connect():
            with socket.socket() as stream:
                stream.settimeout(2)
                stream.connect(("127.0.0.1", int(tcp)))
                stream.sendall(marker.encode("ascii"))
        def send():
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as datagram:
                datagram.sendto(marker.encode("ascii"), ("127.0.0.1", int(udp)))
        def check(operation, expected):
            try:
                operation()
            except socket.timeout:
                if not restricted or operation is not connect:
                    raise
                return "timeout"
            except PermissionError as error:
                # open() 通过 CRT 返回 EACCES，Winsock 保留 WinError。
                if not restricted or (error.winerror or error.errno) != expected:
                    raise
                return "denied"
            if restricted and operation is not send:
                raise RuntimeError("Unexpectedly allowed operation in " + marker)
            return "sent"
        check(lambda: read(outside), errno.EACCES)
        check(lambda: read("../../project-other/outside.txt"), errno.EACCES)
        stream = check(connect, 10013)
        datagram = check(send, 10013)
        if role == "parent":
            subprocess.run([sys.executable, "-s", "-S", "-B", sys.argv[0], mode, "child",
                            outside, tcp, udp], check=True, timeout=20)
        print("PASS", marker, sys.version.split()[0], "AppContainer", value.value, "TCP", stream, "UDP", datagram)
        """;
}
