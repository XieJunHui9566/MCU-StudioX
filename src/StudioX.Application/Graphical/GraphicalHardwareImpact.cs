namespace StudioX.Application;

/// <summary>配置差异和待核对的代码引用分别呈现。引用基于语法线索，不判定预处理后的实际行为。</summary>
public sealed record GraphicalHardwareImpact(string Kind, string Name, string Description, bool Potential,
    IReadOnlyList<GraphicalHardwareLocation> Locations);
