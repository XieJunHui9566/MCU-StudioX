namespace StudioX.Foundation;

using System.Diagnostics;

/// <summary>短命令和持久协议共用的启动边界。进程对象由会话持有，其释放同时回收进程组和私有目录。</summary>
public sealed class ToolProcess : Process
{
    private readonly ToolWorkspace workspace = new();
    internal ProcessJob? Job
    {
        get; private set;
    }

    private ToolProcess()
    {
    }

    public static ToolProcess Launch(ProcessStartInfo start, IReadOnlyDictionary<string, string>? options = null,
        Action<Process>? attachToSession = null, string errorCode = "TOOL_START", IReadOnlyList<string>? remove = null)
    {
        var process = new ToolProcess { StartInfo = start };
        var started = false;
        try
        {
            ToolProcessEnvironment.Apply(start, process.workspace, options, remove);
            if (OperatingSystem.IsWindows() && attachToSession is null)
            {
                process.Job = new ProcessJob();
            }
            started = process.Start();
            if (!started)
            {
                throw new StudioXException(errorCode, "无法启动工具进程：" + start.FileName);
            }
            if (attachToSession is not null)
            {
                attachToSession(process);
            }
            else
            {
                process.Job?.Add(process);
            }
            return process;
        }
        catch
        {
            try
            {
                if (started && !process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            finally
            {
                process.Dispose();
            }
            throw;
        }
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            if (disposing)
            {
                Job?.Dispose();
                workspace.Dispose();
            }
        }
    }
}
