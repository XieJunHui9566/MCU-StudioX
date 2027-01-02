namespace StudioX.Engine;

/// <summary>返回已有工程或厂商配置的检查结果，后续导入前仍须核对构建输入。</summary>
public sealed record ProjectOpenPlan(string Directory, ProjectManifest? Existing = null,
    CubeMxInspection? CubeMx = null, VendorProjectInspection? Vendor = null, string? Warning = null,
    IReadOnlyList<LegacyMdkTarget>? Mdk = null);
