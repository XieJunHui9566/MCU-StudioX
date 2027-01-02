namespace StudioX.Foundation;

using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

/// <summary>持有协议进程、三条标准管道和隔离资源。短命令与持续服务采用相同的 Windows 创建流程。</summary>
public sealed class ToolProtocolProcess : IDisposable
{
    private readonly Stack<IDisposable> resources = new();

    private ToolProtocolProcess()
    {
    }

    internal Process Child { get; private set; } = null!;
    internal ProcessJob? Job
    {
        get; private set;
    }
    public StreamWriter StandardInput { get; private set; } = null!;
    public StreamReader StandardOutput { get; private set; } = null!;
    public StreamReader StandardError { get; private set; } = null!;
    public int Id => Child.Id;
    public int ExitCode => Child.ExitCode;
    public bool HasExited => Child.HasExited;
    public long WorkingSet64 => Child.WorkingSet64;
    public void Refresh() => Child.Refresh();
    public void Kill(bool entireProcessTree) => Child.Kill(entireProcessTree);
    public Task WaitForExitAsync(CancellationToken token = default) => Child.WaitForExitAsync(token);

    public static ToolProtocolProcess Launch(ProcessStartInfo start, IReadOnlyDictionary<string, string>? options = null,
        string errorCode = "TOOL_START", ProcessJob? deviceJob = null, IReadOnlyList<string>? writeDirectories = null)
    {
        if (start.UseShellExecute || start.Arguments.Length != 0 || !start.RedirectStandardInput ||
            !start.RedirectStandardOutput || !start.RedirectStandardError)
        {
            throw new StudioXException(errorCode, "协议进程需要独立管道和参数列表。");
        }
        var result = new ToolProtocolProcess();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var workspace = result.Own(new ToolWorkspace());
                var access = result.Own(new WindowsToolWriteAccess(workspace, writeDirectories ?? [], deviceJob is not null));
                var request = new ProcessRequest(start.FileName, start.ArgumentList.ToArray(), start.WorkingDirectory,
                    Timeout.InfiniteTimeSpan, options)
                {
                    OutputEncoding = start.StandardOutputEncoding
                };
                result.StartWindows(workspace, request, start.FileName,
                    string.IsNullOrEmpty(start.WorkingDirectory) ? workspace.DirectoryPath : start.WorkingDirectory, 0, access, deviceJob);
            }
            else
            {
                var process = result.Own(ToolProcess.Launch(start, options, errorCode: errorCode));
                result.Child = process;
                result.StandardInput = process.StandardInput;
                result.StandardOutput = process.StandardOutput;
                result.StandardError = process.StandardError;
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    internal static ToolProtocolProcess Start(ToolWorkspace workspace, ProcessRequest request, string executable,
        string directory, nint sid, WindowsToolWriteAccess? access, IReadOnlyList<SecurityIdentifier>? toolAccess)
    {
        var result = new ToolProtocolProcess();
        try
        {
            result.StartWindows(workspace, request, executable, directory, sid, access, toolAccess: toolAccess);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private void StartWindows(ToolWorkspace workspace, ProcessRequest request, string executable,
        string directory, nint sid, WindowsToolWriteAccess? access, ProcessJob? deviceJob = null,
        IReadOnlyList<SecurityIdentifier>? toolAccess = null)
    {
        // 父端使用可取消的重叠 I/O，子端保持普通同步标准句柄，调试器不消费输入时也能按期限退出。
        using var stdin = Connect(PipeDirection.Out, out var input);
        using var stdout = Connect(PipeDirection.In, out var output);
        using var stderr = Connect(PipeDirection.In, out var error);
        StandardOutput = Own(new StreamReader(output, request.OutputEncoding ?? Encoding.UTF8));
        StandardError = Own(new StreamReader(error, request.OutputEncoding ?? Encoding.UTF8));
        StandardInput = Own(new StreamWriter(input, new UTF8Encoding(false)) { AutoFlush = true });
        var environment = ToolProcessEnvironment.Create(workspace, executable, request.Environment, request.RemoveEnvironment);
        if (toolAccess != null || access is { DeviceAccess: false } && !request.IsPackageDownload)

        {
            ToolProcessEnvironment.ApplyOfflineDefaults(environment, workspace);
        }
        Job = deviceJob ?? Own(new ProcessJob(isolatedTool: !request.RequiresDeviceAccess));
        Child = Own(WindowsOfflineTool.Launch(sid, access, executable, request.Arguments, directory,
            environment, Job.Handle, stdin.SafePipeHandle, stdout.SafePipeHandle, stderr.SafePipeHandle, toolAccess));
    }

    [SupportedOSPlatform("windows")]
    private NamedPipeClientStream Connect(PipeDirection direction, out NamedPipeServerStream server)
    {
        var name = "StudioX-" + Guid.NewGuid().ToString("N");
        server = Own(new NamedPipeServerStream(name, direction, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, inBufferSize: 16384, outBufferSize: 4096));
        var client = new NamedPipeClientStream(".", name, direction == PipeDirection.In ? PipeDirection.Out : PipeDirection.In,
            PipeOptions.None, TokenImpersonationLevel.Anonymous, HandleInheritability.Inheritable);
        try
        {
            client.Connect(3000);
            server.WaitForConnection();
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private T Own<T>(T resource) where T : IDisposable
    {
        resources.Push(resource);
        return resource;
    }

    public void Dispose()
    {
        List<Exception>? errors = null;
        while (resources.TryPop(out var item))
        {
            try
            {
                item.Dispose();
            }
            catch (IOException error) when (ReferenceEquals(item, StandardInput))
            {
                // 子进程已关闭读端，收尾时 StreamWriter 仍可能尝试刷新被取消的写入。
                Trace.TraceInformation("工具输入管道已关闭。{0}", error);
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }
        if (errors is not null)
        {
            throw new AggregateException("工具进程资源释放失败。", errors);
        }
    }
}
