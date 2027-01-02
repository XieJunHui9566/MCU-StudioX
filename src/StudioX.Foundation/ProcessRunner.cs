namespace StudioX.Foundation;

using System.Diagnostics;
using System.Text;

/// <summary>参数数组传递，不经过 Shell；取消和超时清理整个工具进程树。</summary>
public sealed class ProcessRunner
{
    private const int MaximumLogCharacters = 2 * 1024 * 1024;

    public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
    {
        if (!Path.IsPathFullyQualified(request.Executable) || !File.Exists(request.Executable))
        {
            throw new StudioXException("TOOL_MISSING", $"工具组件不存在：{request.Executable}");
        }
        // Windows 默认管理所有工具进程组。明确要求进程树约束时，其他平台不能静默降低保证。
        if (request.ContainProcessTree && !OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Contained tool processes currently require Windows.");
        }
        if (request.RequiresUserAccess && (request.RequiresDeviceAccess || request.WriteDirectories is not null) ||
            request.RequiresDeviceAccess && request.WriteDirectories is not null ||
            request.IsPackageDownload && request.WriteDirectories is not { Count: > 0 })

        {
            throw new StudioXException("TOOL_MODE", "普通用户、设备和隔离输出权限不能混用。");
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var toolLease = ToolUsageLease.ForExecutable(request.Executable);
        if (OperatingSystem.IsWindows() && !request.RequiresUserAccess &&
            (InstallationActivity.IsApplicationHost || request.WriteDirectories is not null || request.RequiresDeviceAccess))
        {
            using var workspace = new ToolWorkspace();
            return await WindowsOfflineTool.RunRestrictedAsync(workspace, request, cancellationToken).ConfigureAwait(false);
        }
        var start = new ProcessStartInfo(request.Executable)
        {
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // 工具不能继承宿主的 MCP/终端输入管道；未提供输入时主动发送 EOF，禁止隐藏交互等待。
            RedirectStandardInput = true,
            StandardOutputEncoding = request.OutputEncoding ?? Encoding.UTF8,
            StandardErrorEncoding = request.OutputEncoding ?? Encoding.UTF8
        };
        foreach (var argument in request.Arguments)
        {
            start.ArgumentList.Add(argument);
        }
        // 先校验超时配置，避免无效参数在启动之后留下无所有者的子进程。
        using var timeout = new CancellationTokenSource(request.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var process = ToolProcess.Launch(start, request.Environment, remove: request.RemoveEnvironment);
        return await MonitorAsync(process, process.Job, process.StandardOutput, process.StandardError, process.StandardInput,
            request, linked, cancellationToken);
    }

    internal static async Task<ProcessResult> MonitorAsync(Process process, ProcessJob? job, StreamReader stdoutReader,
        StreamReader stderrReader, StreamWriter stdinWriter, ProcessRequest request, CancellationTokenSource linked,
        CancellationToken cancellationToken)
    {
        var output = DrainAsync(stdoutReader, linked.Token, request.Output, request.StreamCompleteOutput);
        var error = DrainAsync(stderrReader, linked.Token, request.Output, request.StreamCompleteOutput);
        var input = WriteInputAsync(stdinWriter, request.StandardInput, linked.Token);
        var timedOut = false;
        try
        {
            await Task.WhenAll(WaitForToolAsync(process, job, linked.Token),
                CancelOnFailureAsync(output, linked), CancelOnFailureAsync(error, linked), CancelOnFailureAsync(input, linked));
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            { /* 退出与取消可能同时发生。 */
            }
            await process.WaitForExitAsync(CancellationToken.None);
            timedOut = !cancellationToken.IsCancellationRequested;
        }
        catch (Exception failure)
        {
            // 输出观察器或管道故障同样结束整个工具树；进程句柄 Dispose 不会终止工具。
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                await process.WaitForExitAsync(CancellationToken.None);
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("工具执行失败，且进程清理未完成。", failure, cleanupFailure);
            }
            throw;
        }
        var stdout = await output;
        var stderr = await error;
        cancellationToken.ThrowIfCancellationRequested();
        return new ProcessResult(process.ExitCode, stdout.Text, stderr.Text, timedOut, stdout.Truncated || stderr.Truncated);
    }

    private static async Task WaitForToolAsync(Process process, ProcessJob? job, CancellationToken token)
    {
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            // 孙进程可能仍持有管道。退出或取消即关闭进程组，不能等读到 EOF 后再回收。
            if (job is not null)
            {
                await job.StopAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task CancelOnFailureAsync(Task operation, CancellationTokenSource lifetime)
    {
        try
        {
            await operation.ConfigureAwait(false);
        }
        catch
        {
            // 一个泵失败后立即取消退出等待和其他泵，不能一直等到用户配置的超时。
            await lifetime.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task WriteInputAsync(StreamWriter writer, string? input, CancellationToken token)
    {
        try
        {
            if (input is not null)
            {
                await writer.WriteLineAsync(input.AsMemory(), token);
            }
        }
        catch (IOException)
        { /* 提前退出的宿主由退出码和原始诊断报告。 */
        }
        finally
        {
            writer.Close();
        }
    }

    private static async Task<(string Text, bool Truncated)> DrainAsync(StreamReader reader, CancellationToken token, IProgress<string>? progress,
        bool streamCompleteOutput)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        int count;
        try
        {
            while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
            {
                var retained = Math.Min(count, MaximumLogCharacters - text.Length);
                text.Append(buffer, 0, retained);
                // 默认观察器与日志同样截断；依赖扫描可显式继续流式处理，缓存的诊断仍保持大小边界。
                var observed = streamCompleteOutput ? count : retained;
                if (observed > 0)
                {
                    progress?.Report(new string(buffer, 0, observed));
                }
                truncated |= retained != count;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        return (text.ToString(), truncated);
    }
}
