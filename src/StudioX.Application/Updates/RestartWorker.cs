namespace StudioX.Application.Updates;

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using static StudioX.Updater.UpdateFiles;

/// <summary>仅供用户目录内已核对的独立 CLI 进程使用。命令行不接受安装目录、可执行文件或补丁地址。</summary>
public static class RestartWorker
{
    public static int Run()
    {
        var updates = UpdateRestart.UserUpdates();
        var worker = Root(At(updates, "worker"));
        if (!At(worker, RestartWorkerFiles.Entry).Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
            !Root(AppContext.BaseDirectory).Equals(worker, StringComparison.OrdinalIgnoreCase) ||
            !Console.IsInputRedirected || !Console.IsOutputRedirected)

        {
            throw new IOException("独立更新进程必须由已安装的 MCU StudioX 启动。");
        }

        using var parent = DesktopParent();
        var executable = parent.MainModule?.FileName ?? throw new IOException("无法确认发起更新的桌面程序。");
        var root = Root(Path.GetDirectoryName(executable)!);
        if (!At(root, UpdateRestart.Desktop).Equals(executable, StringComparison.OrdinalIgnoreCase))

        {
            throw new IOException("更新请求并非来自 MCU StudioX。");
        }
        var request = JsonSerializer.Deserialize<UpdateRestart.Request>(UpdateRestart.Receive(Console.In, UpdateRestart.HandoffTimeout) ?? "")
            ?? throw new IOException("没有收到更新交接请求。");
        if (parent.Id != request.Pid || parent.StartTime.ToUniversalTime().Ticks != request.StartedUtc ||
            !FeedVerification.IsDigest(request.PackageHash))

        {
            throw new IOException("桌面进程身份或补丁标识不匹配。");
        }
        using var files = RestartWorkerFiles.Attach(root, updates);
        if (parent.HasExited || !Confirm(Console.In, Console.Out, UpdateRestart.HandoffTimeout))
        {
            return 1;
        }
        Console.SetOut(TextWriter.Null);
        if (!parent.WaitForExit(120_000))
        {
            UpdateRestart.Result(updates, "工作台未在两分钟内退出，本次更新已取消。");
            return 1;
        }
        return UpdateRestart.ApplyAndRestart(root, updates, request.PackageHash, IdeUpdateService.ApplyPrepared, Restart);
    }

    internal static bool Confirm(TextReader input, TextWriter output, TimeSpan timeout)
    {
        output.WriteLine("READY");
        output.Flush();
        return UpdateRestart.Receive(input, timeout) == "GO";
    }

    private static void Restart(string executable)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false
        };
        start.Environment.Remove("DOTNET_DISABLE_GUI_ERRORS");
        start.Environment["PATH"] = Environment.GetEnvironmentVariable(UpdateRestart.SavedPath);
        start.Environment.Remove(UpdateRestart.SavedPath);
        using var process = Process.Start(start) ?? throw new IOException("工作台重新启动失败。");
    }

    private static Process DesktopParent()
    {
        // 使用系统记录的创建者，不凭管道中自报的 PID 打开任意进程。先保留句柄，后续等待不受 PID 复用影响。
        using var current = Process.GetCurrentProcess();
        if (NtQueryInformationProcess(current.Handle, 0, out var info, Marshal.SizeOf<BasicInfo>(), out _) != 0)

        {
            throw new IOException("无法读取更新进程的创建者。");
        }
        var parent = Process.GetProcessById(checked((int)info.ParentProcessId));
        try
        {
            _ = parent.SafeHandle;
            if (parent.StartTime > current.StartTime || parent.HasExited)
            {
                throw new IOException("桌面进程已退出。");
            }
            return parent;
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        internal nint Reserved1, Peb, Reserved2, Reserved3, ProcessId, ParentProcessId;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int informationClass, out BasicInfo info,
        int length, out int returnLength);
}
