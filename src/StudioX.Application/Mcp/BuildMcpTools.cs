namespace StudioX.Application.Mcp;

using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;
using StudioX.Application.Editing;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>触发已授权的工程构建，并分页保留原始编译日志。</summary>
internal sealed class BuildMcpTools(McpSessionContext context) : StudioXMcpToolProvider(context)
{
    // 后端可能在写入日志前被取消。仅在本会话隔离旧日志，不删除磁盘原文或影响其他会话。
    private sealed record LogVersion(string Path, long Bytes, DateTime CreatedUtc, DateTime WrittenUtc)
    {
        internal static LogVersion? Read(string path)
        {
            var file = new FileInfo(path);
            return file.Exists ? new(path, file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc) : null;
        }
    }

    private volatile LogVersion? previousLog;

    [McpServerTool(Name = "project_build")]
    [Description("按当前宿主授权策略用工程锁定的内置开发环境组件执行配置或编译，不会下载或连接硬件。返回有界诊断和完整日志路径。")]
    public Task<string> ProjectBuildAsync(
        [Description("configure 只配置 CMake，build 编译固件。")]
        string action = "build", CancellationToken cancellationToken = default)
        => RunAsync("project_build", action, false, cancellationToken);

    [McpServerTool(Name = "project_verify")]
    [Description("获得 Build 授权后编译当前工程。仅 simulate=true 且编译成功、输入仍有效时运行当前 AG32 工程配置的 RTL testbench。检查顶层 Success、status、diagnostics 和 nextSteps，不从单项成功推断整体验证通过。不自动重试，不下载或连接硬件。")]
    public Task<string> ProjectVerifyAsync(
        [Description("默认 false，只编译。true 明确要求编译后运行当前工程的 RTL 仿真，时长截断或缺少证据不能通过。")]
        bool simulate = false, CancellationToken cancellationToken = default)
        => RunAsync("project_verify", "build", simulate, cancellationToken);

    private async Task<string> RunAsync(string tool, string action, bool simulate, CancellationToken cancellationToken)
    {
        var manifest = await RequireWorkspaceProjectAsync(cancellationToken).ConfigureAwait(false);
        if (action is not ("build" or "configure"))

        {
            throw new StudioXException("MCP_BUILD_ACTION", "构建动作只能是 build 或 configure。");
        }
        var verify = tool == "project_verify";
        if (Context.AgentEditor is { } editor)

        {
            await editor.SaveForBuildAsync(cancellationToken).ConfigureAwait(false);
        }
        await RequireSavedDocumentsAsync().ConfigureAwait(false);
        await RequireApprovalAsync(tool, action == "configure" ? "使用工程锁定的内置开发环境组件配置 CMake。" :
            simulate ? "编译当前工程，成功后使用工程当前配置运行 RTL testbench，不操作硬件。" :
            "使用工程锁定的内置开发环境组件编译当前工程，不操作硬件。",
            StudioXMcpPermission.Build, cancellationToken).ConfigureAwait(false);
        await RequireSavedDocumentsAsync().ConfigureAwait(false);
        var snapshot = Context.AgentEditor is { } beforeEditor ? await beforeEditor.SnapshotAsync(cancellationToken) : null;
        if (snapshot?.Documents.Any(Dirty) == true || manifest != await RequireWorkspaceProjectAsync(cancellationToken))

        {
            throw new StudioXException("MCP_BUILD_CHANGED", "授权期间工程或编辑器已变化，请核对后重新执行。");
        }

        var logPath = BuildLogPath(manifest);
        using var operation = Context.Operations.Start(tool, TimeSpan.FromMinutes(20), cancellationToken);
        var token = operation.Token;
        try
        {
            previousLog = LogVersion.Read(logPath);
            var report = action == "build"
                ? await Services.Builds.BuildAsync(Project, operation.Progress, token, operation.Output).ConfigureAwait(false)
                : await Services.Builds.ConfigureAsync(Project, operation.Progress, token, operation.Output).ConfigureAwait(false);
            if (logPath.Equals(report.LogPath, StringComparison.OrdinalIgnoreCase))
            {
                previousLog = null;
            }
            var built = report.Success && !report.TimedOut && report.ExitCode is null or 0;
            var diagnostics = McpVerificationDiagnostics.Parse(Project, report.Log, token, out var diagnosticsTruncated);
            if (!built && !diagnostics.Any(d => d.severity == "error"))

            {
                diagnostics = [McpVerificationDiagnostics.Error(report.Summary + "。完整诊断见原始日志。"), .. diagnostics];
            }
            var evidence = action == "build" ? "内置开发环境组件编译，未连接或验证硬件" : "CMake 配置，尚未编译或验证硬件";
            var artifacts = report.Artifacts.Take(12).ToArray();
            var log = LimitOutput(report.Log, verify ? 4200 : 12_000);
            var staleReason = await CheckInputsAsync(manifest, snapshot, action == "build" && built ? report : null, token);
            var stale = staleReason != null;
            if (!verify)
            {
                token.ThrowIfCancellationRequested();
                if (staleReason != null)

                {
                    diagnostics = [McpVerificationDiagnostics.Error(staleReason), .. diagnostics];
                }
                if (action == "build")
                {
                    Context.AgentEditor?.RecordValidation(built, stale);
                }
                operation.Complete(built && !stale, report.ExitCode, report.LogPath, report.TimedOut);
                return McpVerificationDiagnostics.Serialize(new
                {
                    action,
                    Success = built && !stale,
                    report.ExitCode,
                    report.TimedOut,
                    stale,
                    staleReason,
                    evidence,
                    diagnostics,
                    diagnosticsTruncated,
                    nextSteps = NextSteps(stale, built, null),
                    artifacts,
                    report.LogPath,
                    log
                });
            }

            var simulation = new McpSimulationEvidence(simulate ? "skipped" : "not_requested");
            if (simulate && built && !stale)
            {
                token.ThrowIfCancellationRequested();
                simulation = await new HdlWorkflowMcpTools(Context).RunSimulationAsync(token, operation);
                staleReason = await CheckInputsAsync(manifest, snapshot, report, token);
                stale = staleReason != null || simulation.status == "stale";
            }

            token.ThrowIfCancellationRequested();
            var timedOut = report.TimedOut || simulation.status == "timed_out";
            var status = timedOut ? "timed_out" : stale ? "stale" : !built ? "failed" :
                simulate ? simulation.status : "passed";
            var success = status == "passed";
            if (simulation.diagnostic is { } error)

            {
                diagnostics = [error, .. diagnostics];
            }
            if (staleReason != null)

            {
                diagnostics = [McpVerificationDiagnostics.Error(staleReason), .. diagnostics];
            }
            evidence = success
                ? simulate ? "编译通过，RTL 有波形变化并执行到 $finish。未验证断言覆盖率、布局后时序或硬件。"
                           : "编译通过，未请求 RTL 仿真，未验证硬件。"
                : stale ? "工程输入或产物无法核实，验证结果已过期。" : !built ? "编译未通过，未执行 RTL 仿真。" :
                  "编译通过，RTL 仿真失败或证据不足，未验证硬件。";
            Context.AgentEditor?.RecordVerification(evidence);
            operation.Complete(success, report.ExitCode, simulation.LogPath ?? report.LogPath, timedOut);
            return McpVerificationDiagnostics.Serialize(new
            {
                action = "verify",
                Success = success,
                status,
                TimedOut = timedOut,
                stale,
                staleReason,
                evidence,
                diagnostics,
                diagnosticsTruncated,
                nextSteps = NextSteps(stale, built, simulation),
                simulation,
                build = new
                {
                    report.Success,
                    report.ExitCode,
                    report.TimedOut,
                    artifacts,
                    report.LogPath,
                    log
                }
            });
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        {
            if (action == "build")
            {
                Context.AgentEditor?.RecordVerification("操作已取消或超时，验证未完成。");
            }
            var interruption = operation.Interrupted(error);
            if (ReferenceEquals(interruption, error))
            {
                throw;
            }
            throw interruption;
        }
        catch
        {
            if (action == "build")
            {
                Context.AgentEditor?.RecordVerification("验证未完成，请查看原始诊断。");
            }
            throw;
        }
    }

    private static bool Dirty(WorkspaceBufferSnapshot document) => document.Source.IsMissing || document.Text != document.Source.Text;

    private async Task<string?> CheckInputsAsync(ProjectManifest manifest, AgentEditorSnapshot? snapshot,
        BuildReport? report, CancellationToken token)
    {
        try
        {
            if (manifest != await RequireWorkspaceProjectAsync(token))

            {
                return "工程配置在验证期间发生变化。";
            }
            await RequireSavedDocumentsAsync();
            if (Context.AgentEditor is { } editor && snapshot != null)
            {
                var after = await editor.SnapshotAsync(token);
                if (after.Documents.Any(Dirty) || snapshot.Documents.Any(d =>
                    after.Documents.FirstOrDefault(a => a.Source.RelativePath.Equals(d.Source.RelativePath,
                        StringComparison.OrdinalIgnoreCase)) is { } current && current.Text != d.Text))

                {
                    return "编辑器内容在验证期间发生变化。";
                }
            }
            // UI 快照检查可能异步等待，返回后再按实际后端核对磁盘输入与本次镜像，防止读取旧产物。
            if (report != null)

            {
                await Services.Builds.RequireCurrentArtifactsAsync(Project, manifest, report, token);
            }
            return null;
        }
        catch (Exception error) when (error is StudioXException or ModelContextProtocol.McpException
            or IOException or UnauthorizedAccessException or JsonException)
        {
            return "无法核实验证输入或产物仍然有效。" + LimitOutput(error.Message, 480);
        }
    }

    private string[] NextSteps(bool stale, bool built, McpSimulationEvidence? simulation)
    {
        if (stale)
        {
            return ["核对最新编辑内容及工程设置，确认保存后再请求 project_verify。"];
        }
        if (built && (simulation == null || simulation.status is "passed" or "not_requested"))
        {
            return [];
        }
        if (simulation?.code == "HDL_PROJECT")
        {
            return ["该工程未支持 AG32 RTL 仿真。请向用户确认需要的验证范围。"];
        }
        var inspect = !built ? "用 project_build_log 分页核对本次原始编译诊断。" :
            "对照仿真日志，使用 ag32_logic_workflow_settings 只读检查 testbench、记录信号和时长。";
        var edit = Context.AgentEditor != null
            ? "用 editor_read 核对相关行，通过 editor_plan_changes 提议最小修复，获准后使用 editor_apply_plan。"
            : "用 project_read_file 核对相关行，仅获准后用 project_patch_file 修改源码。";
        return [inspect, edit, "有实质修复并获准后，按原验证范围调用 project_verify。不要原样循环重试。"];
    }

    [McpServerTool(Name = "project_operation_status")]
    [Description("查询本 MCP 会话当前或最近的编译、AG32 包自检或三布局验证、ESP 下载阶段、耗时、退出状态及有界原始输出。运行期间可并发查询，状态时间来自主机 UTC。")]
    public async Task<string> ProjectOperationStatusAsync(CancellationToken cancellationToken = default)
    {
        await RequireWorkspaceProjectAsync(cancellationToken).ConfigureAwait(false);
        return Context.Operations.Status();
    }

    [McpServerTool(Name = "project_operation_cancel")]
    [Description("按操作标识请求取消本 MCP 会话的编译、AG32 包自检或三布局验证、ESP 下载。不影响其他会话。返回 stopping 表示仍在清理，需查询终态。下载取消不代表 Flash 已恢复，不自动重试。")]
    public async Task<string> ProjectOperationCancelAsync(
        [Description("project_operation_status 返回的准确 operationId。")]
        string operationId, CancellationToken cancellationToken = default)
    {
        await RequireWorkspaceProjectAsync(cancellationToken).ConfigureAwait(false);
        var tool = Context.Operations.ToolFor(operationId);
        await RequireApprovalAsync("project_operation_cancel", "请求停止本会话当前操作并等待工具进程退出。",
            tool == "firmware_download" ? StudioXMcpPermission.FirmwareDownload : StudioXMcpPermission.Build,
            cancellationToken).ConfigureAwait(false);
        return Context.Operations.Cancel(operationId);
    }

    // 对应各后端的固定发布位置。不信任工具输出中的文件名，不从其他后端回退读取旧日志。
    private string BuildLogPath(ProjectManifest manifest) => PathBoundary.Resolve(Project, manifest.Kind switch
    {
        ProjectKind.Arduino => ".build/arduino/latest/build.log",
        ProjectKind.Pic => ".build/pic/latest/build.log",
        ProjectKind.Zephyr => ".build/zephyr/build.log",
        _ => ".build/studiox-build.log"
    });

    [McpServerTool(Name = "project_build_log")]
    [Description("按字节偏移读取当前工程最近一次 StudioX 编译日志的片段。使用当前构建后端的固定日志路径，不接受任意文件路径。")]
    public async Task<string> ProjectBuildLogAsync(
        [Description("从日志开头起的字节偏移，默认 0。")]
        long offsetBytes = 0,
        [Description("本次读取字节数，范围 1–16000，默认 12000。")]
        int maxBytes = 12000,
        CancellationToken cancellationToken = default)
    {
        var manifest = await RequireWorkspaceProjectAsync(cancellationToken).ConfigureAwait(false);
        if (offsetBytes < 0 || maxBytes is < 1 or > 16000)
        {
            throw new StudioXException("MCP_BUILD_LOG_RANGE", "日志偏移或单次读取长度无效。");
        }
        var path = BuildLogPath(manifest);
        if (previousLog is { } previous && previous == LogVersion.Read(path))

        {
            throw new StudioXException("MCP_BUILD_LOG_MISSING", "本次操作尚未发布新日志。磁盘上的旧日志已保留，请用 project_operation_status 查看本次状态和输出。");
        }
        if (!File.Exists(path))
        {
            throw new StudioXException("MCP_BUILD_LOG_MISSING", "当前工程没有 StudioX 编译日志，请先编译。");
        }
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (offsetBytes > stream.Length)
        {
            throw new StudioXException("MCP_BUILD_LOG_RANGE", "日志偏移超过文件长度。");
        }
        stream.Seek(offsetBytes, SeekOrigin.Begin);
        var buffer = new byte[Math.Min(maxBytes, stream.Length - offsetBytes)];
        var count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            offsetBytes,
            nextOffsetBytes = offsetBytes + count,
            totalBytes = stream.Length,
            endOfFile = offsetBytes + count >= stream.Length,
            text = Encoding.UTF8.GetString(buffer, 0, count)
        });
    }


}
