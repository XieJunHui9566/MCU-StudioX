namespace StudioX.OnlineUpdateValidation;

using System.Diagnostics;
using System.Text.Json;
using StudioX.Application.Updates;
using StudioX.Updater;
using static StudioX.Updater.UpdateFiles;

internal static partial class LiveUpdate
{
    private sealed record Identity(int Pid, long StartedUtc);
    private static long Started(Process process) => process.StartTime.ToUniversalTime().Ticks;
    private static string Marker(Guid id) => @"Local\StudioX.OnlineUpdateValidation." + id.ToString("N");

    private static Process Spawn(string stage, string role)
    {
        var path = Environment.ProcessPath ?? throw new IOException("找不到验收程序。");
        var start = new ProcessStartInfo(path)
        {
            WorkingDirectory = stage,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        if (Path.GetFileName(path).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))

        {
            start.ArgumentList.Add(typeof(LiveUpdate).Assembly.Location);
        }
        start.ArgumentList.Add(role);
        return Process.Start(start) ?? throw new IOException($"不能启动隔离验收子进程。{role}");
    }

    private static Process Identify(int pid, long started)
    {
        var process = Process.GetProcessById(pid);
        try
        {
            _ = process.SafeHandle;
            Ensure(!process.HasExited && Started(process) == started &&
                string.Equals(process.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase),
                "隔离验收子进程身份不符。");
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    private static async Task RunPhaseAsync(string stage, Run run)
    {
        // 控制进程只观察和等待。实际交接双方是两个独立进程，父进程必须先真实退出。
        using var parent = Spawn(stage, "--live-parent");
        var line = await parent.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(90));
        var identity = JsonSerializer.Deserialize<Identity>(line ?? throw new IOException("验收父进程未完成交接。"))!;
        using var worker = Identify(identity.Pid, identity.StartedUtc);
        var parentPid = parent.Id;
        Ensure(parentPid != worker.Id && worker.Id != run.Owner && !parent.HasExited, "更新进程未独立运行。");
        parent.StandardInput.WriteLine("EXIT");
        parent.StandardInput.Flush();
        await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Ensure(parent.ExitCode == 0, "验收父进程异常退出。");
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5));
        Ensure(worker.ExitCode == 0 && File.Exists(At(stage, "worker.json")), "独立更新进程验收未通过。");
        Record(stage, "processes.json", new
        {
            run.Owner,
            parentPid,
            workerPid = worker.Id,
            identity.StartedUtc,
            parentExit = parent.ExitTime.ToUniversalTime(),
            workerExit = worker.ExitTime.ToUniversalTime()
        });
    }

    private static int Child(bool worker)
    {
        // 内部入口无源目录、目标目录或外部命令参数。只认当前验收会话的新建隔离区。
        var stage = Root(Environment.CurrentDirectory);
        var phase = Path.GetFileName(stage);
        Ensure(phase is "rollback" or "success" && Console.IsInputRedirected && Console.IsOutputRedirected,
            "缺少验收交接管道或阶段。");
        var area = Root(Path.GetDirectoryName(stage)!);
        var run = JsonSerializer.Deserialize<Run>(Read(At(area, "run.json"), 4096))!;
        using var owner = Identify(run.Owner, run.StartedUtc);
        using var marker = Mutex.OpenExisting(Marker(run.Id));
        foreach (var name in Sentinels)
        {
            RequireHash(At(area, name), Hash(run.Id.ToByteArray()));
        }
        var root = Root(At(area, "fixture"));
        var updates = Root(At(area, "data/updates"));
        RequireHash(At(root, UpdateFiles.Index), run.BaseHash);
        Ensure(!Path.Exists(At(root, Pending)), "隔离副本有未完成更新。");
        return worker ? Worker(stage, root, updates, run, phase == "rollback") : Parent(stage, root, updates, run);
    }

    private static int Parent(string stage, string root, string updates, Run run)
    {
        using var parent = Process.GetCurrentProcess();
        using var pin = File.OpenRead(At(root, "MCU StudioX.dll"));
        using var files = RestartWorkerFiles.Prepare(root, updates, CancellationToken.None);
        using var worker = Spawn(stage, "--live-worker");
        UpdateRestart.Send(worker.StandardInput, worker.StandardOutput,
            new(parent.Id, Started(parent), run.PackageHash), UpdateRestart.HandoffTimeout);
        Ensure(UpdateRestart.Receive(worker.StandardOutput, UpdateRestart.HandoffTimeout) == "WAITING",
            "更新进程未确认等待桌面退出。");
        Console.WriteLine(JsonSerializer.Serialize(new Identity(worker.Id, Started(worker))));
        Console.Out.Flush();
        Ensure(UpdateRestart.Receive(Console.In, UpdateRestart.HandoffTimeout) == "EXIT", "验收控制进程已中断。");
        return 0;
    }

    private static int Worker(string stage, string root, string updates, Run run, bool rollback)
    {
        var request = JsonSerializer.Deserialize<UpdateRestart.Request>(UpdateRestart.Receive(Console.In, TimeSpan.FromSeconds(30))!)!;
        using var parent = Identify(request.Pid, request.StartedUtc);
        Ensure(request.PackageHash == run.PackageHash && request.Pid != run.Owner, "交接包或进程身份不一致。");
        using var files = RestartWorkerFiles.Attach(root, updates);
        Ensure(RestartWorker.Confirm(Console.In, Console.Out, UpdateRestart.HandoffTimeout), "没有收到 GO。");
        Ensure(!parent.WaitForExit(200), "父进程提前结束。");
        RequireHash(At(root, UpdateFiles.Index), run.BaseHash);
        Console.WriteLine("WAITING");
        Console.Out.Flush();
        Console.SetOut(TextWriter.Null);
        Ensure(parent.WaitForExit(120_000) && parent.ExitCode == 0, "父进程未正常退出。");
        var workerStarted = DateTimeOffset.UtcNow;
        Record(stage, "handoff.json", new
        {
            parentPid = request.Pid,
            request.StartedUtc,
            workerPid = Environment.ProcessId,
            request.PackageHash,
            parentExit = parent.ExitTime.ToUniversalTime(),
            workerStarted,
            readyGo = true,
            parentExited = parent.HasExited
        });
        return ExerciseTransaction(stage, root, updates, run, rollback);
    }
}
