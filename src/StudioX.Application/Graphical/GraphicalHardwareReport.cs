namespace StudioX.Application;

public sealed class GraphicalHardwareReport
{
    private readonly Dictionary<string, List<GraphicalHardwareResource>> bySymbol = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<GraphicalHardwareResource> Resources
    {
        get;
    }
    public IReadOnlyList<GraphicalHardwareImpact> Impacts
    {
        get;
    }
    public IReadOnlyList<string> Warnings
    {
        get;
    }

    internal GraphicalHardwareReport(IEnumerable<(GraphicalHardwareResource Resource, IEnumerable<string> Symbols)> entries,
        IReadOnlyList<GraphicalHardwareImpact> impacts, IReadOnlyList<string> warnings)
    {
        var resources = new List<GraphicalHardwareResource>();
        foreach (var (resource, symbols) in entries)
        {
            resources.Add(resource);
            foreach (var symbol in symbols)
            {
                if (!bySymbol.TryGetValue(symbol, out var items))
                {
                    bySymbol[symbol] = items = [];
                }
                items.Add(resource);
            }
        }
        Resources = resources;
        Impacts = impacts;
        Warnings = warnings;
    }

    /// <summary>按完整 C 标识符查找。GPIO_PIN_9 等缺少端口的常量无法单独确定物理引脚。</summary>
    public IReadOnlyList<GraphicalHardwareResource> Find(string symbol) =>
        !string.IsNullOrWhiteSpace(symbol) && bySymbol.TryGetValue(symbol, out var items) ? items : [];
}
