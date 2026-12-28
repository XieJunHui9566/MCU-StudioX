namespace StudioX.Foundation;

public sealed record ProcessRequest(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory,
    TimeSpan Timeout, IReadOnlyDictionary<string, string>? Environment = null, string? StandardInput = null,
    IReadOnlyList<string>? RemoveEnvironment = null, IProgress<string>? Output = null, bool StreamCompleteOutput = false,
    bool ContainProcessTree = false)
{
    /// <summary>仅显式硬件会话可请求设备访问，保留原有完整性级别并禁用非必要特权。</summary>
    public bool RequiresDeviceAccess
    {
        get; init;
    }
    /// <summary>非空时 Windows 使用低完整性令牌。列出需要写入的 IDE 私有输出目录。</summary>
    public IReadOnlyList<string>? WriteDirectories
    {
        get; init;
    }
    public System.Text.Encoding? OutputEncoding
    {
        get; init;
    }
}
