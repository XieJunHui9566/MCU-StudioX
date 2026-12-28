namespace StudioX.Application;

using StudioX.Engine.Hdl;

/// <summary>提供 AG32 HDL 电路预览用例；界面和 Agent 共用同一综合、输入校验及快照契约。</summary>
public sealed class HdlSchematicService(string runtimeDirectory)
{
    private readonly HdlSchematicEngine engine = new(runtimeDirectory);
    public Task<HdlSchematicSettings> ReadSettingsAsync(string project, CancellationToken token = default) =>
        Task.Run(() => engine.ReadSettingsAsync(project, token), token);
    public Task<HdlSchematicSettings> ReadDesignAsync(string project, CancellationToken token = default) =>
        Task.Run(() => engine.ReadDesignAsync(project, token), token);
    public Task SaveSettingsAsync(string project, HdlSchematicSettings settings, CancellationToken token = default) => engine.SaveSettingsAsync(project, settings, token);
    public Task<HdlSchematicResult> GenerateAsync(string project, HdlSchematicSettings settings, CancellationToken token = default,
        IProgress<string>? progress = null, IProgress<string>? output = null) =>
        Task.Run(() => engine.GenerateAsync(project, settings, token, progress, output), token);
    public Task<(HdlSchematicResult Result, HdlDiagram[] Diagrams)> GeneratePreviewAsync(
        string project, HdlSchematicSettings settings, CancellationToken token,
        IProgress<string>? progress, IProgress<string>? output) => Task.Run(async () =>
    {
        var result = await engine.GenerateAsync(project, settings, token, progress, output);
        progress?.Report("布局 RTL 电路图…");
        // 顶层和大型子模块在可取消的后台操作中准备，小模块仍按需展开。
        var diagrams = result.Modules.Where(m => m.IsTop || m.Cells.Length + m.Ports.Length >= 256)
            .Select(module => HdlDiagramLayout.Create(module, token)).ToArray();
        token.ThrowIfCancellationRequested();
        return (result, diagrams);
    }, token);

    public Task<bool> IsCurrentAsync(HdlSchematicResult result, CancellationToken token = default) =>
        Task.Run(() => engine.IsCurrentAsync(result, token), token);
    public HdlDiagram CreateDiagram(HdlModule module) => HdlDiagramLayout.Create(module);
    public HdlDiagram CreateNeighborhood(HdlModule module, HdlDiagram full, string cellId)
    {
        // 只重排实际邻接的单元及边界端口，保留完整节点 ID、总线下标及原图的自动编号。
        var ids = new HashSet<string>(StringComparer.Ordinal) { cellId };
        foreach (var wire in full.Wires)
        {
            if (wire.SourceNode == cellId)
            {
                ids.Add(wire.TargetNode);
            }
            if (wire.TargetNode == cellId)
            {
                ids.Add(wire.SourceNode);
            }
        }
        var subset = module with
        {
            Cells = module.Cells.Where(cell => ids.Contains("cell:" + cell.Name)).ToArray(),
            Ports = module.Ports.Where(port => ids.Contains("port:" + port.Name)).ToArray()
        };
        var labels = full.Nodes.Where(node => ids.Contains(node.Id)).ToDictionary(node => node.Id, node => node.Label);
        var local = HdlDiagramLayout.Create(subset);
        return local with
        {
            Nodes = local.Nodes.Select(node => node with { Label = labels.GetValueOrDefault(node.Id, node.Label) }).ToArray()
        };
    }

    public Task ExportSvgAsync(HdlDiagram diagram, string path, CancellationToken token = default) =>
        Task.Run(() => File.WriteAllTextAsync(path, HdlDiagramSvg.Write(diagram), token), token);
}
