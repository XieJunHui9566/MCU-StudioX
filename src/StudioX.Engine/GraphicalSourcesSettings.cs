namespace StudioX.Engine;

using System.Text.Json.Serialization;

/// <summary>显式选择的用户目录。内容独立于每次重新生成的厂商工程文件。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GraphicalSourcesSettings(bool Enabled, string[] Directories, string[] Definitions, string? Target = null)
{
    public int FormatVersion { get; init; } = 1;
    public static GraphicalSourcesSettings Default => new(false, ["Application", "BSP", "Components"], []);
}
