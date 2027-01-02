namespace StudioX.Application;

/// <summary>相对工程的源码路径，行号从 1 开始。Symbol 是在该行实际命中的标识符。</summary>
public sealed record GraphicalHardwareLocation(string Path, int Line, string Symbol);
