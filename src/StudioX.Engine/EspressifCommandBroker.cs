namespace StudioX.Engine;

using System.Buffers.Binary;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using StudioX.Foundation;

/// <summary>低完整性 Ninja 无法建立 AppContainer。宿主只启动已持有租约的固定入口，不代为解析工程参数或打开工程指定的文件。</summary>
[SupportedOSPlatform("windows")]
internal sealed class EspressifCommandBroker : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime;
    private readonly Task[] workers;
    private readonly WindowsBuildSandbox sandbox;
    private readonly string launcher;
    private readonly string build;
    private readonly Dictionary<string, string> options;
    private static readonly UnicodeEncoding Unicode = new(false, false, true);

    internal EspressifCommandBroker(WindowsBuildSandbox sandbox, string launcher, string build,
        Dictionary<string, string> environment, CancellationToken token)
    {
        this.sandbox = sandbox;
        this.launcher = launcher;
        this.build = build;
        // 构建脚本不能向宿主提交环境变量、能力 SID 或额外权限。自定义命令的 Python 使用容器自身的用户配置。
        options = new(environment, StringComparer.OrdinalIgnoreCase);
        foreach (var key in options.Keys.Where(k => k.StartsWith("STUDIOX_", StringComparison.OrdinalIgnoreCase)).ToArray())

        {
            options.Remove(key);
        }
        options.Remove("PYTHONPATH");
        var id = Guid.NewGuid().ToString("N");
        var channels = new List<NamedPipeServerStream>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                channels.Add(CreateChannel(id, i == 0));
            }
        }
        catch
        {
            foreach (var pipe in channels)
            {
                pipe.Dispose();
            }
            throw;
        }
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        workers = channels.Select(ServeAsync).ToArray();
        environment["STUDIOX_CUSTOM_PIPE"] = id;
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        using (pipe)
        {
            var token = lifetime.Token;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    using var timed = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timed.CancelAfter(TimeSpan.FromSeconds(10));
                    var length = new byte[4];
                    await pipe.ReadExactlyAsync(length, timed.Token).ConfigureAwait(false);
                    var count = BinaryPrimitives.ReadInt32LittleEndian(length);
                    if (count is < 8 or > 131072 || count % 2 != 0)
                    {
                        throw new InvalidDataException("Invalid request size");
                    }
                    var body = new byte[count];
                    await pipe.ReadExactlyAsync(body, timed.Token).ConfigureAwait(false);
                    var text = Unicode.GetString(body);
                    if (text[^1] != '\0')
                    {
                        throw new InvalidDataException("Invalid request terminator");
                    }
                    var args = text[..^1].Split('\0');
                    if (args.Length < 2 || args.Length > 16384 || args[0].Length == 0 || args[1].Length == 0)

                    {
                        throw new InvalidDataException("Invalid argument count");
                    }
                    timed.CancelAfter(Timeout.InfiniteTimeSpan);
                    // 仅在容器内切换实际工作目录，避免宿主访问 UNC、设备或工程提供的链接。
                    var request = new ProcessRequest(launcher, ["--dispatch", .. args], build, TimeSpan.FromMinutes(20),
                        options, RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
                    {
                        WriteDirectories = [build]
                    };
                    ProcessResult result;
                    try
                    {
                        result = await sandbox.RunAsync(request, token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is Win32Exception or StudioXException or IOException or UnauthorizedAccessException)
                    {
                        result = new ProcessResult(125, "", "StudioX ESP: " + error.Message + "\n", false, false);
                    }
                    timed.CancelAfter(TimeSpan.FromSeconds(30));
                    var stdout = Encoding.UTF8.GetBytes(result.StandardOutput);
                    var stderr = Encoding.UTF8.GetBytes(result.StandardError +
                        (result.TimedOut ? "\nStudioX ESP: custom command timed out.\n" : "") +
                        (result.OutputTruncated ? "\nStudioX ESP: custom command output truncated.\n" : ""));
                    var header = new byte[12];
                    BinaryPrimitives.WriteInt32LittleEndian(header, result.TimedOut ? 125 : result.ExitCode);
                    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), stdout.Length);
                    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), stderr.Length);
                    await pipe.WriteAsync(header, timed.Token).ConfigureAwait(false);
                    await pipe.WriteAsync(stdout, timed.Token).ConfigureAwait(false);
                    await pipe.WriteAsync(stderr, timed.Token).ConfigureAwait(false);
                    // 直到启动器关闭才断开，防止尚未读取的尾部诊断丢失。
                    await pipe.ReadAsync(length, timed.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or InvalidDataException or DecoderFallbackException)
                {
                    System.Diagnostics.Trace.TraceWarning("ESP 构建命令连接已关闭：" + error.Message);
                }
                finally
                {
                    if (pipe.IsConnected)
                    {
                        pipe.Disconnect();
                    }
                    else if (!token.IsCancellationRequested)
                    {
                        try
                        {
                            pipe.Disconnect();
                        }
                        catch (InvalidOperationException)
                        { /* 尚未连接或已由对端断开。 */
                        }
                    }
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Dispose();
        }
    }

    private static NamedPipeServerStream CreateChannel(string id, bool first)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var acl = $"D:P(A;;GA;;;{identity.User!.Value})S:(ML;;NW;;;LW)";
        if (!OutputLabel.ConvertStringSecurityDescriptorToSecurityDescriptor(acl, 1, out var descriptor, out _))

        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        try
        {
            var security = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            // 同一用户、仅本地、首实例排他。管道没有模拟客户端的操作，子程序固定为容器内的内置入口。
            const uint duplexOverlapped = 3 | 0x40000000, firstInstance = 0x80000, rejectRemote = 8;
            var handle = CreateNamedPipe(@"\\.\pipe\StudioX-Esp-" + id,
                duplexOverlapped | (first ? firstInstance : 0), rejectRemote, 4, 16384, 16384, 0, ref security);
            try
            {
                if (handle.IsInvalid)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }
                return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        finally
        {
            OutputLabel.LocalFree(descriptor);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Size;
        public nint Descriptor;
        public int Inherit;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint open, uint mode, uint max,
        uint outputSize, uint inputSize, uint timeout, ref SecurityAttributes attributes);
}
