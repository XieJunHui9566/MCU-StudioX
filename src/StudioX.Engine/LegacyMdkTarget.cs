namespace StudioX.Engine;

/// <summary>文件相对所选根目录。只有文件、目标名和器件声明同时一致才可复用。</summary>
public sealed record LegacyMdkTarget(string File, string Name, string Device);
