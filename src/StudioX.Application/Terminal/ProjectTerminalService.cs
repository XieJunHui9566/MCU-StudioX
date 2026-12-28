namespace StudioX.Application.Terminal;

using StudioX.Engine;
using StudioX.Foundation;

public sealed class ProjectTerminalService(GitRepositoryService git) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object sync = new();
    private ConsoleScreen screen = new();
    private PseudoConsoleProcess? shell;
    private ToolWorkspace? workspace;
    private string? directory;
    private bool running;
    private string status = "打开工程后启动终端。";
    private Task monitor = Task.CompletedTask;
    public ProjectTerminalSnapshot Snapshot()
    {
        lock (sync)
        {
            return new(running, directory, status, screen.Snapshot());
        }
    }
    public async Task StartAsync(string projectDirectory)
    {
        await gate.WaitAsync();
        try
        {
            await StopCoreAsync();
            if (!System.IO.Directory.Exists(projectDirectory))
            {
                throw new DirectoryNotFoundException(projectDirectory);
            }
            var source = new PseudoConsoleProcess();
            lock (sync)
            {
                screen = new();
                directory = Path.GetFullPath(projectDirectory);
                status = "正在启动工程终端…";
                screen.Reply += reply => _ = ReplyAsync(source, reply);
            }
            source.Output += text =>
            {
                lock (sync)
                {
                    screen.Feed(text);
                }
            };
            source.ReadError += ex =>
            {
                lock (sync)
                {
                    status = ex.ToString();
                }
            };
            var session = new ToolWorkspace();
            try
            {
                var command = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
                var environment = ToolProcessEnvironment.Create(session, command, git.Environment());
                // 交互终端保留 Windows 自带的命令解释器，不能将用户 PATH 附加给 Git 或构建任务。
                environment["PATH"] += Path.PathSeparator + Path.Combine(Path.GetDirectoryName(command)!, "WindowsPowerShell", "v1.0");
                environment["PROMPT"] = "$P$G";
                await Task.Run(() => source.Start(command, "/d /q /k \"chcp 65001 >nul\"", directory, environment, 120, 20));
            }
            catch
            {
                session.Dispose();
                await source.DisposeAsync();
                throw;
            }
            workspace = session;
            shell = source;
            lock (sync)
            {
                running = true;
                status = "命令提示符 · 内置 Git · UTF-8";
            }
            monitor = MonitorAsync(source);
        }
        finally
        {
            gate.Release();
        }
    }
    private async Task MonitorAsync(PseudoConsoleProcess source)
    {
        await source.Completion;
        lock (sync)
        {
            running = false;
            status = $"终端已结束 · 退出代码 {source.ExitCode}";
        }
    }
    private async Task ReplyAsync(PseudoConsoleProcess source, string reply)
    {
        try
        {
            await source.WriteAsync(reply);
        }
        catch (Exception ex)
        {
            lock (sync)
            {
                status = ex.Message;
            }
        }
    }
    public Task SendAsync(string input) => shell?.WriteAsync(input) ?? throw new InvalidOperationException("请先启动工程终端。");
    public void ClearHistory()
    {
        lock (sync)
        {
            screen.ClearHistory();
        }
    }
    public void Resize(int columns, int rows)
    {
        columns = Math.Clamp(columns, 40, 240);
        rows = Math.Clamp(rows, 6, 80);
        lock (sync)
        {
            if (screen.Columns == columns && screen.Rows == rows)
            {
                return;
            }
            screen.Resize(columns, rows);
        }
        shell?.Resize(columns, rows);
    }
    public async Task StopAsync()
    {
        await gate.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            gate.Release();
        }
    }
    private async Task StopCoreAsync()
    {
        if (shell is { } source)
        {
            // Stop 杀掉 Job 后等待 monitor 完成，再允许新会话接管状态。
            var stop = source.DisposeAsync().AsTask();
            try
            {
                await Task.WhenAll(monitor, stop);
            }
            finally
            {
                shell = null;
                workspace?.Dispose();
                workspace = null;
            }
        }
        lock (sync)
        {
            running = false;
        }
    }
    public async ValueTask DisposeAsync() => await StopAsync();
}
