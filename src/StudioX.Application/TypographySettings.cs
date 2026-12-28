namespace StudioX.Application;

/// <summary>工作台界面字体偏好，独立于编辑器字体及背景媒体。</summary>
public sealed record TypographySettings(int FormatVersion = 1, string FontFamily = "Segoe UI, Microsoft YaHei UI", double FontSize = TypographySettings.DefaultSize)
{
    public const int MinimumSize = 11;
    public const int DefaultSize = 13;
    public const int MaximumSize = 24;
}
