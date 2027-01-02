namespace StudioX.Engine;

/// <summary>从图形配置到保存的工程共用同一来源。配置软件和实际构建入口分开，CubeMX 也可导出 MDK。</summary>
public sealed record GraphicalProjectAdapter(string Generator, string Extension, string DevicePrefix)
{
    public static GraphicalProjectAdapter CubeMx { get; } = new("STM32CubeMX", ".ioc", "STM32");
    public static GraphicalProjectAdapter At32 { get; } = new("AT32 Work Bench", ".atwp", "AT32");
    public static GraphicalProjectAdapter Gd32 { get; } = new("GD32 Embedded Builder", ".gdc", "GD32");
    public static GraphicalProjectAdapter Py32 { get; } = new("PY32Studio", ".pysprj", "PY32");
    public static IReadOnlyList<GraphicalProjectAdapter> All { get; } = Array.AsReadOnly(new[] { CubeMx, At32, Gd32, Py32 });

    public static GraphicalProjectAdapter? FromFile(string path)
    {
        var extension = Path.GetExtension(path);
        return All.FirstOrDefault(adapter => adapter.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase));
    }

    public static string? ConfigurationFile(ProjectManifest? project) => project switch
    {
        { Kind: ProjectKind.CubeMx, CubeMx: { } cube } => cube.IocFile,
        { Kind: ProjectKind.Vendor, Vendor: { Generator: LegacyMdkService.Generator } mdk } => mdk.CubeMxFile,
        { Kind: ProjectKind.Vendor, Vendor: { } vendor } => vendor.ConfigurationFile,
        _ => null
    };

    public static GraphicalProjectAdapter? For(ProjectManifest? project)
    {
        if (ConfigurationFile(project) is not { Length: > 0 } file || FromFile(file) is not { } adapter)
        {
            return null;
        }
        if (project?.Kind == ProjectKind.CubeMx || project?.Vendor?.Generator == LegacyMdkService.Generator)

        {
            return adapter == CubeMx ? CubeMx : null;
        }
        return adapter != CubeMx && adapter.Generator == project?.Vendor?.Generator ? adapter : null;
    }
}
