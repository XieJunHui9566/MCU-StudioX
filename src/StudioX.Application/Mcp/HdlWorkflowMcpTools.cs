namespace StudioX.Application.Mcp;

using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

/// <summary>Agent 与界面共用联合构建配置及事件仿真，不隐式连接硬件。</summary>
internal sealed class HdlWorkflowMcpTools(McpSessionContext context) : StudioXMcpToolProvider(context)
{
    [McpServerTool(Name = "ag32_logic_workflow_settings")]
    [Description("读取 AG32 自定义逻辑构建与 RTL 仿真配置。可提供 build_json 或 simulation_json 保存完整配置（需要 FileWrite 授权）。源码、包含目录和 SDC 均为工程相对路径。构建配置的 timingOptimization 支持 Fast、Balanced（默认）、HighPerformance。project_build 会联合编译 MCU 与 FPGA。配置保存本身不构建或下载。")]
    public async Task<string> SettingsAsync(string? build_json = null, string? simulation_json = null, CancellationToken cancellationToken = default)
    {
        var manifest = await Ag32NativeBuildService.RequireSettingsProjectAsync(Project, cancellationToken);
        var changed = false;
        if (build_json is not null || simulation_json is not null)
        {
            await RequireSavedDocumentsAsync();
            var build = build_json == null ? null : JsonSerializer.Deserialize<Ag32NativeBuildSettings>(build_json, JsonStore.Options)
                ?? throw new ArgumentException("构建配置为空。");
            var simulation = simulation_json == null ? null : JsonSerializer.Deserialize<HdlSimulationSettings>(simulation_json, JsonStore.Options)
                ?? throw new ArgumentException("仿真配置为空。");
            var files = new List<ProjectFileDelta>();
            if (build != null)
            {
                Ag32NativeBuildService.ValidateSettings(Project, build);
                files.Add(await SnapshotAsync(Ag32NativeBuildSettings.RelativePath, build, cancellationToken));
            }
            if (simulation != null)
            {
                HdlSimulationEngine.Validate(Project, simulation);
                files.Add(await SnapshotAsync(HdlSimulationSettings.RelativePath, simulation, cancellationToken));
            }
            files.RemoveAll(f => f.Before != null && f.Before.AsSpan().SequenceEqual(f.After));
            if (files.Count != 0)
            {
                await RequireApprovalAsync("ag32_logic_workflow_settings", "保存当前工程的配置：" +
                    string.Join("、", files.Select(f => f.Path)), StudioXMcpPermission.FileWrite, cancellationToken);
                await RequireSavedDocumentsAsync();
                using var lease = Context.BeginProjectWrite(cancellationToken);
                if (manifest != await Ag32NativeBuildService.RequireSettingsProjectAsync(Project, cancellationToken))

                {
                    throw new StudioXException("CHECKPOINT_CONFLICT", "授权期间工程配置已变化，请重新读取。");
                }
                if (build != null)
                {
                    Ag32NativeBuildService.ValidateSettings(Project, build);
                }
                if (simulation != null)
                {
                    HdlSimulationEngine.Validate(Project, simulation);
                }
                // 两份配置共同定义本轮验证的输入，第二份写入失败时不能把第一份留在工程中。
                var invalidate = files.Any(f => f.Path == Ag32NativeBuildSettings.RelativePath);
                Context.Checkpoints.Commit("ag32_logic_workflow_settings", files,
                    invalidate ? () => Ag32NativeBuildService.Invalidate(Project) : null, cancellationToken);
                Context.AgentEditor?.InvalidateValidation();
                changed = true;
            }
        }
        return JsonSerializer.Serialize(new
        {
            changed,
            build = await Services.HdlWorkflow.ReadBuildAsync(Project, cancellationToken),
            simulation = await Services.HdlWorkflow.ReadSimulationAsync(Project, cancellationToken)
        });
    }

    private async Task<ProjectFileDelta> SnapshotAsync<T>(string path, T value, CancellationToken token)
    {
        var next = JsonSerializer.SerializeToUtf8Bytes(value, JsonStore.Options);
        if (next.Length > 1024 * 1024)

        {
            throw new StudioXException("CHECKPOINT_LIMIT", "逻辑配置超过 1 MiB，无法记录检查点。");
        }
        return new(path, await ReadSettingsBytesAsync(path, token), next);
    }

    private async Task<byte[]?> ReadSettingsBytesAsync(string relative, CancellationToken token)
    {
        var path = PathBoundary.Resolve(Project, relative);
        if (!File.Exists(path))
        {
            return null;
        }
        await using var file = File.OpenRead(path);
        if (file.Length > 1024 * 1024)
        {
            throw new StudioXException("CHECKPOINT_LIMIT", "逻辑配置超过 1 MiB，无法记录检查点。");
        }
        var data = new byte[file.Length];
        await file.ReadExactlyAsync(data, token);
        return data;
    }

    [McpServerTool(Name = "ag32_logic_simulate")]
    [Description("使用内置 Icarus Verilog 运行工程配置的 RTL testbench，返回 VCD、原始日志、时间单位及信号摘要。需要 Build 授权，不下载。检查 status 和 diagnostic，时长截断或缺少完成证据不能算通过。没有验证硬件、布局后时序或断言覆盖率。")]
    public async Task<string> SimulateAsync(CancellationToken cancellationToken = default)
    {
        await RequireWorkspaceProjectAsync(cancellationToken);
        await RequireSavedDocumentsAsync();
        await RequireApprovalAsync("ag32_logic_simulate", "运行 RTL testbench 并生成本地 VCD 波形，不连接硬件。", StudioXMcpPermission.Build, cancellationToken);
        await RequireSavedDocumentsAsync();
        var result = await RunSimulationAsync(cancellationToken);
        await RequireSavedDocumentsAsync();
        return McpVerificationDiagnostics.Serialize(result);
    }

    internal async Task<McpSimulationEvidence> RunSimulationAsync(CancellationToken token,
        McpOperationTracker.Operation? operation = null)
    {
        var output = new McpSimulationOutput(operation?.Output);
        try
        {
            var settings = await Services.HdlWorkflow.ReadSimulationAsync(Project, token);
            var result = await Services.HdlWorkflow.SimulateAsync(Project, settings, token, operation?.Progress, output);
            output.Complete();
            // 再读配置，覆盖读取设置至仿真引擎生成输入快照之间的修改。
            var current = await Services.HdlWorkflow.IsCurrentAsync(result, token) &&
                JsonSerializer.Serialize(settings) == JsonSerializer.Serialize(await Services.HdlWorkflow.ReadSimulationAsync(Project, token));
            return McpSimulationEvidence.From(result, output, current);
        }
        catch (StudioXException error) when (operation != null)
        {
            // 联合验证要保留已完成的编译结果。独立仿真继续沿用原 MCP 错误契约。
            token.ThrowIfCancellationRequested();
            output.Complete();
            return McpSimulationEvidence.Failed(Project, error, output);
        }
    }
}
