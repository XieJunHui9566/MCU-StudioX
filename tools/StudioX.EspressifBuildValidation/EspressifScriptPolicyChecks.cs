using System.Globalization;
using System.Net;
using System.Net.Sockets;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>仅用临时文件、回环监听器和已校验的 SDK Python 验证 IDF 前端及其子脚本的离线策略。</summary>
internal static class EspressifScriptPolicyChecks
{
    internal static async Task<int> RunAsync(string runtime, string output)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows ESP script policy only.");
        }
        if (Path.Exists(output))
        {
            throw new IOException("Use a new output directory.");
        }
        var data = Directory.CreateDirectory(Path.Combine(output, "data")).FullName;
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        const string id = "espressif.idf";
        var directory = PathBoundary.Resolve(catalog.RootDirectory, id);
        var versions = Directory.EnumerateDirectories(directory)
            .Where(path => File.Exists(Path.Combine(path, "toolset.json"))).Order(StringComparer.Ordinal).ToArray();
        if (versions.Length == 0)
        {
            throw new InvalidOperationException("No installed component for " + id);
        }
        foreach (var path in versions)
        {
            using var lease = ToolUsageLease.Acquire(path);
            var tools = await catalog.ResolveAsync(id, Path.GetFileName(path), "esp-idf", cancel.Token);
            var sdk = new EspressifProjectSettings(tools.Manifest.Purpose!, "esp32c3",
                EspressifSdkIdentity.DeclaredVersion(tools.Manifest));
            var fixture = PathBoundary.Resolve(output, id + "/" + tools.Manifest.Version);
            await CheckAsync(fixture, tools, sdk, cancel.Token);
            var sessions = Path.Combine(data, "tool-sessions");
            if (Directory.Exists(sessions) && Directory.EnumerateFileSystemEntries(sessions).Any())

            {
                throw new InvalidOperationException("A tool session was left after " + id);
            }
            Console.WriteLine($"PASS {id} {tools.Manifest.Version} control, frontend and Python child, no tool sessions");
        }
        return 0;
    }

    private static async Task CheckAsync(string fixture, ResolvedToolset tools, EspressifProjectSettings sdk, CancellationToken token)
    {
        var project = Directory.CreateDirectory(Path.Combine(fixture, "project")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(fixture, "project-other")).FullName;
        var script = Path.Combine(project, "probe.py");
        await File.WriteAllTextAsync(script, Probe, token);
        await File.WriteAllTextAsync(Path.Combine(project, "allowed.txt"), "inside", token);
        await File.WriteAllTextAsync(Path.Combine(sibling, "outside.txt"), "outside", token);
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var tcpPort = ((IPEndPoint)tcp.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        var udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port.ToString(CultureInfo.InvariantCulture);
        var environment = await EspressifBuildEnvironment.CreateAsync(project, tools, sdk, token);
        var python = EspressifNativePath.ForExecutable(tools.Tool("python"));
        var directory = EspressifNativePath.ForProject(project);
        async Task RunAsync(bool restricted)
        {
            var mode = restricted ? "parent" : "control";
            string[] arguments = [EspressifNativePath.ForProject(script), mode, sibling, tcpPort, udpPort];
            var result = await new ProcessRunner().RunAsync(new(python, restricted
                    ? EspressifScriptPolicy.Frontend(arguments) : ["-s", "-B", .. arguments], directory,
                TimeSpan.FromSeconds(60), environment, RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
            {
                WriteDirectories = [directory]
            }, token);
            var text = result.StandardOutput + Environment.NewLine + result.StandardError;
            await File.WriteAllTextAsync(Path.Combine(fixture, mode + ".log"), text, token);
            Console.WriteLine(text);
            if (!result.Success || result.OutputTruncated || !result.StandardOutput.Contains("PASS " + mode, StringComparison.Ordinal) ||
                restricted && !result.StandardOutput.Contains("PASS child", StringComparison.Ordinal))

            {
                throw new InvalidOperationException($"ESP {mode} probe failed, exit={result.ExitCode}, timeout={result.TimedOut}.");
            }
        }

        // 两组使用同一 Python、读写范围和本地端点。对照组必须能读取测试文件且真正到达监听器。
        await RunAsync(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var connection = await tcp.AcceptTcpClientAsync(timeout.Token);
        var packet = await udp.ReceiveAsync(timeout.Token);
        if (connection.Client.RemoteEndPoint is not IPEndPoint peer || !IPAddress.IsLoopback(peer.Address) ||
            !IPAddress.IsLoopback(packet.RemoteEndPoint.Address) || !packet.Buffer.AsSpan().SequenceEqual("local"u8))

        {
            throw new InvalidOperationException("Unexpected control peer or payload.");
        }

        using var workspace = new ToolWorkspace();
        await EspressifScriptPolicy.PrepareAsync(workspace, project, tools.RootDirectory, environment, token);
        await RunAsync(true);
        if (tcp.Pending() || udp.Available != 0)
        {
            throw new InvalidOperationException("A restricted connection reached a listener.");
        }
    }

    private const string Probe = """
        import asyncio, os, socket, subprocess, sys
        mode, sibling, tcp, udp = sys.argv[1:]
        restricted = mode != "control"
        assert bool(getattr(sys.modules.get("sitecustomize"), "_studiox_offline", False)) == restricted
        with open("allowed.txt") as f:
            assert f.read() == "inside"
        with open(os.path.join(os.environ["IDF_PATH"], "version.txt")) as f:
            assert f.read().strip()
        with open(os.path.join(os.environ["TEMP"], "local.txt"), "w") as f:
            f.write("private")
        left, right = socket.socketpair()
        with left, right:
            left.sendall(b"x")
            assert right.recv(1) == b"x"
        async def wake():
            await asyncio.sleep(0)
        asyncio.run(wake())

        def denied(operation, prefix):
            try:
                operation()
            except PermissionError as exc:
                if prefix not in str(exc):
                    raise
                return
            raise RuntimeError("unexpectedly allowed: " + prefix)

        outside = os.path.join(sibling, "outside.txt")
        def read(path):
            with open(path) as f:
                assert f.read() == "outside"
        def resolve():
            # 数字地址和 AI_NUMERICHOST 只触发本地解析 API，不向外部 DNS 发包。
            return socket.getaddrinfo("127.0.0.1", 0, socket.AF_INET, socket.SOCK_STREAM, 0, socket.AI_NUMERICHOST)
        with socket.socket() as stream, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as datagram:
            stream.settimeout(2)
            def connect():
                stream.connect(("127.0.0.1", int(tcp)))
            def send():
                datagram.sendto(b"local", ("127.0.0.1", int(udp)))
            if restricted:
                denied(lambda: read(outside), "STUDIOX_ESP_INPUT")
                denied(lambda: read(os.path.join("..", "project-other", "outside.txt")), "STUDIOX_ESP_INPUT")
                denied(lambda: os.listdir(sibling), "STUDIOX_ESP_INPUT")
                denied(lambda: os.chdir(".."), "STUDIOX_ESP_INPUT")
                denied(connect, "STUDIOX_ESP_OFFLINE: socket.connect")
                denied(send, "STUDIOX_ESP_OFFLINE: socket.sendto")
                denied(resolve, "STUDIOX_ESP_OFFLINE: socket.getaddrinfo")
                denied(lambda: stream.bind(("127.0.0.1", 0)), "STUDIOX_ESP_OFFLINE: socket.bind")
            else:
                read(outside)
                assert resolve()
                connect()
                send()
        if mode == "parent":
            subprocess.run([sys.executable, "-s", "-B", sys.argv[0], "child", sibling, tcp, udp], check=True, timeout=20)
        print("PASS", mode, sys.version.split()[0], "files, TCP/UDP, resolver, socketpair, asyncio")
        """;
}
