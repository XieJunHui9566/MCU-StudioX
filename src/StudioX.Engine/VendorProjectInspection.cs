namespace StudioX.Engine;

/// <summary>配置文件声明的型号与构建描述，不授予构建、下载或调试能力。</summary>
public sealed record VendorProjectInspection(string Generator, string ConfigurationFile, string DeclaredDevice,
    IReadOnlyList<string> BuildFiles, IReadOnlyList<string> DeviceSources, IReadOnlyList<string> MissingSourceDirectories)
{
    internal string? RegenerationWarning
    {
        get; init;
    }
}
