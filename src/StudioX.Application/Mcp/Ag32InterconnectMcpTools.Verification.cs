namespace StudioX.Application.Mcp;

using System.ComponentModel;
using ModelContextProtocol.Server;
using StudioX.Foundation;

internal sealed partial class Ag32InterconnectMcpTools
{
    [McpServerTool(Name = "ag32_ip_verify")]
    [Description("对已应用的 AG32 软IP工程联合编译 MCU 与 FPGA，用 666、888、321 三个种子分别首轮布线。expected_revision 来自最新 ag32_interconnect_read。返回每个布局的实际时钟、建立/保持余量、覆盖、资源和关键路径。可通过 project_operation_status 查询进度。不会下载或操作硬件。")]
    public async Task<string> VerifyAsync(string expected_revision, CancellationToken cancellationToken = default)
    {
        if (Context.AgentEditor is { } editor)
        {
            await editor.SaveForBuildAsync(cancellationToken).ConfigureAwait(false);
        }
        var board = await ReadBoardAsync(cancellationToken).ConfigureAwait(false);
        if (expected_revision != board.Revision)
        {
            throw Stale();
        }
        var snapshot = board.Snapshot;
        var design = snapshot.Interconnect!;
        if (!snapshot.CanEdit || design.NeedsIpRefresh || design.Ips.Length == 0)

        {
            throw Invalid("请先应用有效的软 IP 设计，再验证当前工程。");
        }
        var preview = Ag32PinPlanningService.PreviewSoftIp(snapshot, design.Links, design.Ips);
        var missing = preview.Pads.Where(p => !snapshot.Assignments.Any(a => a.Function == p.Name)).ToArray();
        if (missing.Length != 0)
        {
            throw Invalid("请先完成封装脚分配。" + string.Join("、", missing.Take(10).Select(p => p.Name)));
        }
        const string tool = "ag32_ip_verify";
        await RequireApprovalAsync(tool, $"联合编译 {snapshot.DeviceId}，按工程 SYSCLK {snapshot.Clocks.SysMhz} MHz " +
            "执行三布局时序验证。会更新本工程构建产物，不连接硬件。", StudioXMcpPermission.Build, cancellationToken).ConfigureAwait(false);
        if ((await ReadBoardAsync(cancellationToken).ConfigureAwait(false)).Revision != board.Revision)
        {
            throw Stale();
        }
        var before = Context.AgentEditor is { } start ? await start.SnapshotAsync(cancellationToken) : null;
        using var operation = Context.Operations.Start(tool, TimeSpan.FromMinutes(20), cancellationToken,
            PathBoundary.Resolve(Project, ".build/studiox-build.log"));
        try
        {
            var (build, layouts) = await Services.Builds.VerifyAg32Async(Project, operation.Progress,
                operation.Token, operation.Output).ConfigureAwait(false);
            string? staleReason = null;
            try
            {
                if ((await ReadBoardAsync(operation.Token).ConfigureAwait(false)).Revision != board.Revision)

                {
                    staleReason = "画布已变化。";
                }
            }
            catch (Exception ex) when (ex is StudioXException or ModelContextProtocol.McpException or IOException or UnauthorizedAccessException)
            {
                staleReason = LimitOutput(ex.Message, 600);
            }
            if (Context.AgentEditor is { } finish && before != null)
            {
                var after = await finish.SnapshotAsync(operation.Token);
                if (after.Documents.Any(d => d.Text != d.Source.Text) || before.Documents.Any(d =>
                    after.Documents.FirstOrDefault(a => a.Source.RelativePath.Equals(d.Source.RelativePath,
                        StringComparison.OrdinalIgnoreCase)) is { } current && current.Text != d.Text))

                {
                    staleReason = "编译期间编辑器内容已改变。";
                }
            }
            var stale = staleReason != null;
            var complete = layouts.Select(l => l.Seed).Order().SequenceEqual([321, 666, 888]) && layouts.Count(l => l.Selected) == 1;
            var passed = build.Success && !stale && complete && layouts.All(l => l.Passed &&
                l.SysMhz is > 0 && l.SysMhz == snapshot.Clocks.SysMhz && l.Resources != null);
            const decimal requiredMarginNs = 0.100m;
            var verified = passed && layouts.All(l => l.MarginNs >= requiredMarginNs);
            Context.AgentEditor?.RecordLayoutValidation(build.Success, stale, passed, verified);
            operation.Complete(verified, build.ExitCode, build.LogPath, build.TimedOut);
            return Json(new
            {
                board.Revision,
                buildSuccess = build.Success,
                stale,
                staleReason,
                allLayoutsPassed = passed,
                verified,
                requiredMarginNs,
                requestedSysMhz = snapshot.Clocks.SysMhz,
                layouts,
                worstMarginNs = complete && layouts.All(l => l.MarginNs != null) ? layouts.Min(l => l.MarginNs) : null,
                artifacts = build.Artifacts.Take(12),
                build.ExitCode,
                build.TimedOut,
                build.LogPath,
                hardwareConnected = false,
                diagnostics = build.Success ? null : build.Log.Length > 5500 ? build.Log[^5500..] : build.Log,
                scope = "工程约束下的片内离线时序。板外链路和实板未验证。"
            });
        }
        catch (OperationCanceledException ex) when (operation.Token.IsCancellationRequested)
        {
            Context.AgentEditor?.RecordValidation(false, false);
            var error = operation.Interrupted(ex);
            if (ReferenceEquals(error, ex))
            {
                throw;
            }
            throw error;
        }
        catch
        {
            Context.AgentEditor?.RecordValidation(false, false);
            throw;
        }
    }
}
