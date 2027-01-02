namespace StudioX.Application;

/// <summary>来自厂商工程文件的明确声明。Line 用于导航回原始配置，不代表引脚电气验证或下载资格。</summary>
public sealed record GraphicalHardwareResource(string Kind, string Name, string Value, int Line,
    IReadOnlyList<GraphicalHardwareLocation> Locations);
