namespace StudioX.Application;

/// <summary>Regions 仅含两侧都存在唯一匹配标记且内容已改变的区域。缺失标记只报告风险。</summary>
public sealed record GraphicalSnapshotChange(string Path, string Kind, int Preserved, int AtRisk, IReadOnlyList<string> Regions);
