namespace StudioX.Engine;

/// <summary>相对工程路径。目录下次出现时自动加入，预览不会创建目录或修改原件。</summary>
public sealed record GraphicalSourcesPlan(GraphicalSourcesSettings Settings, string[] Sources,
    string[] IncludeDirectories, string[] MissingDirectories);
