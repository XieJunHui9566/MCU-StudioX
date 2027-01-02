namespace StudioX.Engine;

using StudioX.Foundation;

/// <summary>版本来自受索引的 SDK 文件，不根据目录名或安装者的机器环境猜测。</summary>
public static class EspressifSdkIdentity
{
    public static string DeclaredVersion(ToolsetManifest manifest) => manifest.ComponentVersions?.GetValueOrDefault(manifest.Purpose ?? "") ?? manifest.Version;

    public static async Task ValidateAsync(ResolvedToolset tools, EspressifProjectSettings settings, CancellationToken token = default)
    {
        if (settings.Framework != "esp-idf" || tools.Manifest.Purpose != settings.Framework || DeclaredVersion(tools.Manifest) != settings.SdkVersion)
        {
            throw new StudioXException("ESPRESSIF_TOOLSET", "工程的 SDK 身份与开发环境组件不一致。");
        }
        EspressifToolsetRequirements.ValidateResources(tools.Manifest, tools.RootDirectory);
        var sdkRelative = tools.Manifest.ResourceDirectories!["idf"];
        var versionRelative = sdkRelative + "/version.txt";
        var versionFile = PathBoundary.Resolve(tools.RootDirectory, versionRelative);
        if (!tools.Manifest.Sha256.ContainsKey(versionRelative) || !File.Exists(versionFile) || new FileInfo(versionFile).Length > 256)
        {
            throw new StudioXException("ESPRESSIF_SDK_VERSION", "SDK 版本文件缺失、未索引或超出限制。");
        }
        var version = (await File.ReadAllTextAsync(versionFile, token)).Trim().TrimStart('v');
        if (version != settings.SdkVersion)
        {
            throw new StudioXException("ESPRESSIF_SDK_VERSION", $"SDK 实际版本 {version} 与工程声明 {settings.SdkVersion} 不同。");
        }
        var caps = sdkRelative + "/components/soc/" + settings.Target + "/include/soc/soc_caps.h";
        if (!tools.Manifest.Sha256.ContainsKey(caps) || !File.Exists(PathBoundary.Resolve(tools.RootDirectory, caps)))
        {
            throw new StudioXException("ESPRESSIF_SDK_TARGET", "所选 SDK 不包含工程目标的芯片支持：" + settings.Target);
        }
    }

    /// <summary>新建与准备工程时只检查必要入口，不扫描组件目录或运行工具。</summary>
    public static async Task ValidateEntrypointsAsync(ResolvedToolset tools, EspressifProjectSettings settings, CancellationToken token = default)
    {
        await ValidateAsync(tools, settings, token);
        // 通用别名可能来自另一颗芯片，只检查工程目标的明确角色。
        var suffix = ResolvedToolset.EspressifSuffix(settings.Target);
        foreach (var role in new[] { "python", "cmake", "ninja", "git", "gcc-" + suffix, "gxx-" + suffix, "objcopy-" + suffix, "size-" + suffix })
        {
            var file = tools.Tool(role);
            if (!File.Exists(file) || !tools.Manifest.Sha256.ContainsKey(Path.GetRelativePath(tools.RootDirectory, file).Replace('\\', '/')))
            {
                throw new StudioXException("TOOL_MISSING", "工具入口缺失或未索引：" + role);
            }
        }
    }
}
