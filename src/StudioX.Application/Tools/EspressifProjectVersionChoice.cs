namespace StudioX.Application.Tools;

using StudioX.Packages;

public sealed record EspressifProjectVersionChoice(string SdkVersion, string ComponentVersion, InstalledPack? Pack,
    string DeviceId, string TemplateId, EspressifVersionState State, string Message)
{
    public bool CanCreate => Pack is not null && State is EspressifVersionState.Ready or EspressifVersionState.Missing;

    public bool Matches(InstalledPack pack, string deviceId, string templateId) =>
        Pack is not null && DeviceId == deviceId && TemplateId == templateId &&
        Pack.Manifest.Id == pack.Manifest.Id && Pack.Manifest.Version == pack.Manifest.Version &&
        Pack.ContentHash == pack.ContentHash;

    /// <summary>器件包下拉框折叠了各版本，默认只选已就绪的 SDK。用户亲自选的版本失效时保留原因，不回退。</summary>
    public static EspressifProjectVersionChoice? ChooseInitial(IReadOnlyList<EspressifProjectVersionChoice> choices,
        InstalledPack current, string deviceId, string templateId, EspressifProjectVersionChoice? requested)
    {
        var candidates = choices.Where(c => c.DeviceId == deviceId && c.TemplateId == templateId &&
            (c.Pack is null || c.Pack.Manifest.Id == current.Manifest.Id));
        if (requested is not null && requested.DeviceId == deviceId &&
            (requested.Pack is null || requested.Pack.Manifest.Id == current.Manifest.Id))
        {
            return candidates.FirstOrDefault(c => c.SdkVersion == requested.SdkVersion &&
                c.ComponentVersion == requested.ComponentVersion && (requested.Pack is null || c.Pack is null ||
                c.Pack.Manifest.Version == requested.Pack.Manifest.Version && c.Pack.ContentHash == requested.Pack.ContentHash));
        }
        // 版本服务已按 SDK 和组件版本倒序排列。当前包可用时沿用，否则取首个可用版本。
        var ready = candidates.Where(c => c.State == EspressifVersionState.Ready && c.Pack is not null);
        return ready.FirstOrDefault(c => c.Matches(current, deviceId, templateId)) ?? ready.FirstOrDefault();
    }

    public string DisplayName => (SdkVersion.Length == 0 ? "ESP-IDF" : $"ESP-IDF {SdkVersion}") + $" · 组件 {ComponentVersion} · " + (State switch
    {
        EspressifVersionState.Ready => "已安装",
        EspressifVersionState.Missing => "组件未安装",
        EspressifVersionState.Disabled => "已禁用",
        EspressifVersionState.PackMissing => "缺少匹配器件包",
        _ => "需要修复"
    });
}
