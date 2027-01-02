namespace StudioX.Application;

using System.Text.Json.Serialization;

/// <summary>记录保护文件时对应的 Git 位置。Prefix 为工程在工作树中的相对目录。</summary>
public sealed record GraphicalSnapshotGit(string? Branch, string? Head, string Prefix)
{
    [JsonIgnore]
    public string Display => (Branch ?? "分离 HEAD") + " · " + (Head == null ? "尚无提交" : Head[..8]);
}
