namespace StudioX.Application.Updates;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using StudioX.Foundation;
using StudioX.Updater;
using static StudioX.Updater.UpdateFiles;

/// <summary>准备阶段不启动子进程。工作台确认关闭后才交接，取消关闭仅需释放准备结果。</summary>
internal sealed class UpdateRestart : IDisposable
{
    internal const string Desktop = "MCU StudioX.exe";
    internal const string Argument = "--studiox-update-worker";
    internal const string SavedPath = "MCUSTUDIOX_RESTART_WORKBENCH_PATH";
    internal static readonly TimeSpan HandoffTimeout = TimeSpan.FromSeconds(15);
    internal sealed record Request(int Pid, long StartedUtc, string PackageHash);
    private readonly string packageHash;
    private RestartWorkerFiles? prepared;

    private UpdateRestart(RestartWorkerFiles prepared, string packageHash) =>
        (this.prepared, this.packageHash) = (prepared, packageHash);

    internal static string UserUpdates()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("重启更新仅支持 Windows。");
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Root(At(Root(local), "MCUStudioX/updates"));
    }

    internal static UpdateRestart Prepare(string root, string updatesDirectory, string packageHash, CancellationToken token)
    {
        root = Root(root);
        if (!Root(updatesDirectory).Equals(UserUpdates(), StringComparison.OrdinalIgnoreCase) ||
            !Root(AppContext.BaseDirectory).Equals(root, StringComparison.OrdinalIgnoreCase) ||
            !At(root, Desktop).Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
            !FeedVerification.IsDigest(packageHash))

        {
            throw new IOException("重启更新只能由本机安装的 MCU StudioX 桌面发起。");
        }
        return new UpdateRestart(RestartWorkerFiles.Prepare(root, updatesDirectory, token), packageHash);
    }

    internal void Start()
    {
        using var files = Interlocked.Exchange(ref prepared, null) ?? throw new ObjectDisposedException(nameof(UpdateRestart));
        using var parent = Process.GetCurrentProcess();
        var start = new ProcessStartInfo(files.Executable)
        {
            WorkingDirectory = files.DirectoryPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { Argument }
        };
        foreach (var key in start.Environment.Keys.ToArray())

        {
            if (key.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) ||
                            key.StartsWith("COMPLUS_", StringComparison.OrdinalIgnoreCase) ||
                            key.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase) ||
                            key.StartsWith("COR_", StringComparison.OrdinalIgnoreCase))

            {
                start.Environment.Remove(key);
            }
        }
        start.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";
        // 独立进程仅从系统路径解析原生依赖。只把原值作为数据交给它，在重启工作台时原样还原。
        start.Environment[SavedPath] = start.Environment.TryGetValue("PATH", out var path) ? path : null;
        start.Environment["PATH"] = Environment.SystemDirectory + ";" + Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using var worker = Process.Start(start) ?? throw new IOException("独立更新进程启动失败。");
        using var input = worker.StandardInput;
        Send(input, worker.StandardOutput, new Request(parent.Id, parent.StartTime.ToUniversalTime().Ticks, packageHash), HandoffTimeout);
    }

    internal static void Send(TextWriter input, TextReader output, Request request, TimeSpan timeout)
    {
        input.WriteLine(JsonSerializer.Serialize(request));
        input.Flush();
        // 子进程须先持有真实父进程句柄及独立运行区的租约。超时或交接中断时它只会收到 EOF。
        var ready = Receive(output, timeout);
        if (ready != "READY")
        {
            throw new IOException(ready ?? "独立更新进程未接管任务。");
        }
        input.WriteLine("GO");
        input.Flush();
    }

    // Console.In 包装为同步 TextReader，即使调用 ReadLineAsync 也可能在返回任务前阻塞。
    internal static string? Receive(TextReader input, TimeSpan timeout) =>
        Task.Run(input.ReadLine).WaitAsync(timeout).GetAwaiter().GetResult();

    public void Dispose() => Interlocked.Exchange(ref prepared, null)?.Dispose();

    // 离线验收可替换事务和启动动作，不会调用实际工作台。生产入口只传入固定的签名更新流程。
    internal static int ApplyAndRestart(string root, string updatesDirectory, string packageHash,
        Action<string, string, string> apply, Action<string> replay)
    {
        root = Root(root);
        updatesDirectory = Root(updatesDirectory);
        Exception? failure = null;
        try
        {
            var before = new ReleaseBaseline(root).Manifest;
            var original = before.Digest(Desktop);
            try
            {
                apply(root, updatesDirectory, packageHash);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            // 事务释放更新锁后再次核对。占用冲突、残缺回滚或异常恢复标记均不应额外拉起一个工作台。
            using (InstallationActivity.EnterUpdate(root))
            {
                if (Path.Exists(At(root, Pending)))
                {
                    throw new IOException("更新尚未恢复，请先运行更新器 recover。");
                }
                var after = new ReleaseBaseline(root).Manifest;
                if (after.Digest(Desktop) != original || failure != null && after.Fingerprint != before.Fingerprint)

                {
                    throw new IOException("无法确认桌面入口或原安装已恢复。");
                }
                if (failure != null)

                {
                    foreach (var name in before.Paths.Where(CanReplace))

                    {
                        RequireHash(At(root, name), before.Digest(name));
                    }
                }
            }
            var executable = At(root, Desktop);
            using var entry = File.OpenRead(executable);
            WindowsFileIdentity.RequireSingleLink(executable);
            RequireHash(executable, original);
            Result(updatesDirectory, failure == null ? "更新成功，已通过启动验证。" :
                $"更新失败，已核对原版本并重新启动。{failure.Message}");
            replay(executable);
            return failure == null ? 0 : 1;
        }
        catch (Exception ex)
        {
            Result(updatesDirectory, $"未能完成更新并重新启动。{failure?.Message} {ex.Message}");
            return 1;
        }
    }

    internal static void Result(string updates, string message)
    {
        var result = At(Root(updates), "last-result.txt");
        if (File.Exists(result))
        {
            WindowsFileIdentity.RequireSingleLink(result);
        }
        var temporary = At(updates, $"result-{Guid.NewGuid():N}.tmp");
        try
        {
            WriteNew(temporary, Encoding.UTF8.GetBytes($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}"));
            File.Move(temporary, result, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
