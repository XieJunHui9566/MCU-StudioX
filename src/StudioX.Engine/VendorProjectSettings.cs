namespace StudioX.Engine;

/// <summary>转换为独立 CMake 后，原工程名和目标仅用于标识来源及保留探针设置。</summary>
public sealed record VendorProjectSettings(string ConfigurationFile, string Generator, string? TargetName = null,
    string? CubeMxFile = null, string? MdkDevice = null, bool MdkBuildOnly = false, ArmCMakeTarget? CMakeTarget = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool StandaloneCMake => CMakeTarget != null;
}
