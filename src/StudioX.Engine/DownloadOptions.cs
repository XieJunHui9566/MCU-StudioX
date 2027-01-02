namespace StudioX.Engine;

public sealed record DownloadOptions(string ProbeId, int SpeedKhz, string? Serial = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseStLinkHla
    {
        get; init;
    }

    // 仅从本机用户目录装入，不允许导入的工程、MCP 参数或下载设置指定设备绑定。
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? BoardFingerprint
    {
        get; init;
    }
}
