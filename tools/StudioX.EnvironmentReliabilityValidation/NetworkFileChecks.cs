namespace StudioX.EnvironmentReliabilityValidation;

using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using StudioX.Foundation;

/// <summary>只使用新建的测试文件和本机回环监听器，核对工具及其后代的实际权限。</summary>
[SupportedOSPlatform("windows")]
internal static class NetworkFileChecks
{
    internal static async Task RunAsync(string runtime, string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("需要新的隔离验证目录。");
        }
        var data = Path.Combine(output, "data");
        ToolWorkspace.Configure(data);
        var outside = Directory.CreateDirectory(Path.Combine(output, "sibling")).FullName;
        var secret = Path.Combine(outside, "private.txt");
        File.WriteAllText(secret, "private");
        var folderRights = Rights(outside);
        var fileRights = Rights(secret);
        using (var workspace = new ToolWorkspace())

        {
            await ProbeAsync(runtime, workspace, secret);
        }
        if (Rights(outside) != folderRights || Rights(secret) != fileRights || File.ReadAllText(secret) != "private" ||
            Directory.EnumerateFileSystemEntries(outside).Count() != 1)

        {
            throw new InvalidOperationException("External files or ACLs changed");
        }
        if (Directory.EnumerateFileSystemEntries(Path.Combine(data, "tool-sessions")).Any())

        {
            throw new InvalidOperationException("Tool session left behind");
        }
        Console.WriteLine("PASS external files and ACLs unchanged and no tool session left behind");
    }

    private static async Task ProbeAsync(string runtime, ToolWorkspace workspace, string secret)
    {
        var tools = workspace.DirectoryPath;
        var input = Directory.CreateDirectory(Path.Combine(workspace.DirectoryPath, "只读 输入")).FullName;
        var build = Directory.CreateDirectory(Path.Combine(workspace.DirectoryPath, "run")).FullName;
        foreach (var file in Directory.EnumerateFiles(PathBoundary.Resolve(runtime, "stc-isp")))

        {
            File.Copy(file, PathBoundary.Resolve(tools, Path.GetFileName(file)));
        }

        var script = Path.Combine(tools, "probe.py");
        var source = Path.Combine(input, "source.txt");
        File.WriteAllText(script, Probe);
        File.WriteAllText(source, "input");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(4);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // 部分 Windows 版本丢弃回环连接包，等待两次 Winsock 自身的连接超时，不能把进程超时当成拒绝。
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var token = deadline.Token;
        var runner = new ProcessRunner();
        ProcessRequest Command(string mode) => new(Path.Combine(tools, "python.exe"),
            ["-I", "-B", script, source, secret, build, port.ToString(System.Globalization.CultureInfo.InvariantCulture), mode],
            tools, TimeSpan.FromSeconds(80));

        // 正对照使用相同的解释器、Winsock 调用与地址。外部防火墙拦截或监听器失效不能误记为沙箱阻断。
        var control = await runner.RunAsync(Command("control") with
        {
            WriteDirectories = []
        }, token);
        if (!control.Success || !listener.Pending())
        {
            throw new InvalidOperationException("Loopback control failed. " + control.StandardError);
        }
        using (var peer = await listener.AcceptTcpClientAsync(token))

        {
            if (peer.Client.RemoteEndPoint is not IPEndPoint ep || !IPAddress.IsLoopback(ep.Address))

            {
                throw new InvalidOperationException("Unexpected control peer");
            }
        }
        Console.WriteLine("PASS same interpreter can read fixture and connect to local listener outside AppContainer");

        var result = await WindowsOfflineTool.RunAsync(workspace, Command("tool"), token);
        if (!result.Success || listener.Pending())

        {
            throw new InvalidOperationException($"Unexpected isolated tool result {result.ExitCode}. {result.StandardOutput} {result.StandardError}");
        }
        foreach (var mode in new[] { "tool", "descendant" })
        {
            var message = File.ReadAllText(Path.Combine(build, mode + ".txt"));
            if (!message.StartsWith(mode + " denied ", StringComparison.Ordinal))

            {
                throw new InvalidOperationException("Missing probe result for " + mode);
            }
            Console.WriteLine("PASS " + message);
        }
        if (File.ReadAllText(source) != "input" || File.ReadAllText(script) != Probe)

        {
            throw new InvalidOperationException("Read-only input changed");
        }
    }

    internal static string Rights(string path)
    {
        FileSystemSecurity security = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl()
            : new FileInfo(path).GetAccessControl();
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        // 自动继承的历史位可能由系统更新，实际 ACE、顺序、所有者和保护位均须保持一致。
        descriptor.SetFlags(descriptor.ControlFlags & ~ControlFlags.DiscretionaryAclAutoInherited);
        return descriptor.GetSddlForm(AccessControlSections.All);
    }

    // 随包的精简解释器没有 _socket.pyd。只连接父进程选定的本机 TCP 端口，不使用 DNS 或外部服务。
    internal const string Probe = """
        import ctypes as c, os, subprocess, sys
        source, secret, build, port, mode = sys.argv[1:]
        control = mode == 'control'
        token, flag, size = c.c_void_p(), c.c_uint(), c.c_uint()
        api = c.windll.advapi32
        if not api.OpenProcessToken(c.c_void_p(-1), 8, c.byref(token)):
            raise c.WinError()
        try:
            if not api.GetTokenInformation(token, 29, c.byref(flag), 4, c.byref(size)):
                raise c.WinError()
            if bool(flag.value) == control:
                raise RuntimeError('unexpected TokenIsAppContainer')
        finally:
            c.windll.kernel32.CloseHandle(token)

        def denied(path, access):
            try:
                with open(path, access):
                    pass
            except PermissionError:
                return
            raise RuntimeError('unexpected file access: ' + path)

        with open(source, 'rb') as f:
            if f.read() != b'input':
                raise RuntimeError('input not readable')
        if control:
            with open(secret, 'rb') as f:
                if f.read() != b'private':
                    raise RuntimeError('invalid sibling file')
        else:
            denied(secret, 'rb')
            denied(secret, 'r+b')
            denied(secret + '.new', 'xb')
            denied(source, 'r+b')
            denied(__file__, 'r+b')

        ws = c.windll.ws2_32
        last_error = ws.WSAGetLastError
        ws.socket.restype = c.c_size_t
        if ws.WSAStartup(0x202, c.create_string_buffer(512)):
            raise RuntimeError('WSAStartup failed')
        try:
            s = c.c_size_t(ws.socket(2, 1, 6))
            if s.value == c.c_size_t(-1).value:
                status, error = -1, last_error()
                if error != 10013:
                    raise c.WinError(error)
            else:
                try:
                    address = bytes([2, 0]) + int(port).to_bytes(2, 'big') + bytes([127, 0, 0, 1]) + bytes(8)
                    status = ws.connect(s, address, len(address))
                    error = last_error() if status else 0
                finally:
                    ws.closesocket(s)
        finally:
            ws.WSACleanup()
        if control:
            if error:
                raise c.WinError(error)
        else:
            if not status or error not in (10013, 10051, 10060, 10061):
                raise RuntimeError('unexpected loopback result: ' + str(error))
            with open(os.path.join(build, mode + '.txt'), 'x') as f:
                f.write(mode + ' denied sibling read/write, input/tool writes and loopback connect, WSA ' + str(error))
            if mode == 'tool':
                subprocess.run([sys.executable, '-I', '-B', *sys.argv[:-1], 'descendant'], check=True, timeout=36)
        """;
}
