namespace StudioX.Engine;

/// <summary>单个工程写入事务的字节快照。null 表示文件不存在，空数组表示空文件。</summary>
public sealed record ProjectFileDelta(string Path, byte[]? Before, byte[]? After);
