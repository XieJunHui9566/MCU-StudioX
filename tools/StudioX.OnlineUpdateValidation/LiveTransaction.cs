namespace StudioX.OnlineUpdateValidation;

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using StudioX.Application.Updates;
using StudioX.Updater;
using static StudioX.Updater.UpdateFiles;

internal static partial class LiveUpdate
{
    private static int ExerciseTransaction(string stage, string root, string updates, Run run, bool rollback)
    {
        var probe = Directory.CreateDirectory(At(stage, "startup")).FullName;
        var key = new LocalUpdateKey(Directory.CreateDirectory(At(updates, "isolated-key")).FullName);
        using var offline = new OnlineUpdateFeed(new Offline());
        bool reachedTarget = false, failedAsExpected = false, restored = false;
        int restartPid = 0;

        void CheckStartup(string install, string scratch)
        {
            Ensure(install == root && Path.Exists(At(root, Pending)) &&
                Root(scratch).StartsWith(At(root, ".studiox-update") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "启动验证未在预期的隔离事务中运行。");
            RequireHash(At(root, UpdateFiles.Index), run.TargetHash);
            reachedTarget = true;
            // 将自检证据单独保存到验收区，避免成功提交或回滚清理事务目录时丢失。
            if (!rollback)
            {
                StartupProbe.Run(install, probe);
                CheckRendering(Directory.EnumerateDirectories(probe, "probe-*").Single());
                return;
            }

            // 只在这一刻独占隔离副本的入口。要求真正发起自检并收到 Windows 拒绝，绝不改写已签名的包或程序。
            using var blocked = new FileStream(At(root, UpdateRestart.Desktop), FileMode.Open, FileAccess.Read, FileShare.None);
            try
            {
                StartupProbe.Run(install, probe);
            }
            catch (Win32Exception error) when (error.NativeErrorCode is 5 or 32 or 33)
            {
                failedAsExpected = true;
                Record(stage, "startup-denied.json", new
                {
                    error.NativeErrorCode,
                    error.Message,
                    run.TargetHash
                });
                throw;
            }
            throw new InvalidOperationException("独占启动入口未能触发预期的启动失败。");
        }

        void Apply(string install, string directory, string digest)
        {
            try
            {
                IdeUpdateService.ApplyVerified(install, directory, digest, offline, CheckStartup, key);
            }
            catch (IOException) when (failedAsExpected)
            {
                Ensure(!Path.Exists(At(root, Pending)), "启动失败后仍保留恢复标记。");
                RequireHash(At(root, UpdateFiles.Index), run.BaseHash);
                restored = true;
                throw;
            }
        }

        void Replay(string executable)
        {
            Ensure(executable == At(root, UpdateRestart.Desktop) && restartPid == 0 && reachedTarget &&
                restored == rollback && failedAsExpected == rollback && !Path.Exists(At(root, Pending)),
                "提交或回滚未验证，拒绝启动。");
            RequireHash(At(root, UpdateFiles.Index), rollback ? run.BaseHash : run.TargetHash);
            var output = Directory.CreateDirectory(At(stage, "restart")).FullName;
            // 重启不携带更新器的自检授权，覆盖正常入口对运行锁和恢复标记的检查。
            var start = Hidden(executable, output);
            start.ArgumentList.Add("--smoke");
            start.ArgumentList.Add(output);
            using var desktop = Process.Start(start) ?? throw new IOException("无法启动隔离桌面。");
            WaitOwned(desktop, 90_000);
            CheckRendering(output);
            restartPid = desktop.Id;
        }

        var code = UpdateRestart.ApplyAndRestart(root, updates, run.PackageHash, Apply, Replay);
        var result = new UpdateCache(updates).LastResult();
        Ensure(code == (rollback ? 1 : 0) && restartPid != 0 && result != null &&
            reachedTarget && failedAsExpected == rollback && restored == rollback,
            $"独立更新进程未完成预期的启动与恢复。{result}");
        Record(stage, "worker.json", new
        {
            pid = Environment.ProcessId,
            code,
            reachedTarget,
            failedAsExpected,
            restored,
            restartPid,
            result,
            run.PackageHash
        });
        return 0;
    }

    private static ProcessStartInfo Hidden(string executable, string output)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        start.Environment.Clear();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["SystemRoot"] = start.Environment["WINDIR"] = windows;
        start.Environment["PATH"] = Environment.SystemDirectory + ";" + windows;
        start.Environment["USERPROFILE"] = start.Environment["HOME"] = output;
        start.Environment["APPDATA"] = start.Environment["LOCALAPPDATA"] = output;
        start.Environment["TMP"] = start.Environment["TEMP"] = output;
        start.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";
        return start;
    }

    private static void WaitOwned(Process child, int milliseconds)
    {
        if (!child.WaitForExit(milliseconds))
        {
            child.Kill(entireProcessTree: true);
            child.WaitForExit(10_000);
            throw new TimeoutException($"验收子进程 {child.Id} 超时。");
        }
        Ensure(child.ExitCode == 0, $"验收子进程 {child.Id} 非正常退出，代码 {child.ExitCode}。");
    }

    private static void CheckRendering(string output)
    {
        Ensure(!Path.Exists(At(output, "error.txt")) &&
            Encoding.UTF8.GetString(Read(At(output, "result.txt"), 4096)).TrimEnd() ==
                "Window initialized; two subscribers received simulation frames; dark/light rendered.",
            "桌面自检结果异常。");
        foreach (var name in new[] { "studiox.dark.png", "studiox.light.png" })
        {
            using var image = File.OpenRead(At(output, name));
            var header = new byte[8];
            image.ReadExactly(header);
            Ensure(image.Length > 32 && header[0] == 0x89 && header.AsSpan(1).SequenceEqual("PNG\r\n\u001a\n"u8),
                $"主题截图无效。{name}");
        }
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            throw new InvalidOperationException("退出交接后必须只使用已签名的本地缓存。");
    }
}
