namespace StudioX.Engine;

using System.Reflection;
using StudioX.Foundation;

/// <summary>基础映射的固定身份、保护和布局检查属于下载实现，不能由工程文本替换。</summary>
public static class Ag32PinMappingTargetScript
{
    private static readonly Lazy<string> Canonical = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("StudioX.Engine.Ag32PinMapping.Target.cfg")
            ?? throw new StudioXException("AG32_MAPPING_CONFIG", "缺少内置 AG32 下载检查脚本。");
        using var reader = new StreamReader(stream);
        return Normalize(reader.ReadToEnd());
    });

    // 新系列包按完整料号命名；仅兼容同一已验证目标的两个路径，仍核对全部脚本内容。
    public static bool IsSupportedPath(string path) => path is "debug/ag32vf303.cfg" or "debug/ag32vf303cct6.cfg";

    internal static bool IsSupportedPath(Ag32DeviceProfile profile, string path) => profile.SupportsVerifiedDownload
        ? IsSupportedPath(path)
        : string.Equals(path, $"debug/{profile.DeviceId.ToLowerInvariant()}.cfg", StringComparison.Ordinal);

    public static string RequireCompatible(string projectDirectory, string targetScript = "debug/ag32vf303.cfg")
    {
        if (!IsSupportedPath(targetScript))
        {
            throw new StudioXException("AG32_MAPPING_CONFIG", "AG32 下载检查脚本路径不属于已验证的 AG32VF303CCT6 器件包。");
        }
        var path = PathBoundary.Resolve(projectDirectory, "device/" + targetScript);
        if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024 ||
            !string.Equals(Normalize(File.ReadAllText(path)), Canonical.Value, StringComparison.Ordinal))
        {
            throw new StudioXException("AG32_MAPPING_CONFIG", "AG32 下载检查脚本已变化或版本不匹配；请恢复匹配器件包的配置后下载映射。");
        }
        // 实际进程执行内置内容；检查后外部改写工程文件也不能删除保护或加入选项字节操作。
        return Canonical.Value;
    }

    internal static string RequireCompatible(string projectDirectory, Ag32DeviceProfile profile, string targetScript)
    {
        if (profile.SupportsVerifiedDownload)
        {
            return RequireCompatible(projectDirectory, targetScript);
        }

        // 已生成工程携带旧器件包的禁用占位脚本。只接受该料号的原始占位文本，实际执行内置检查。
        var path = PathBoundary.Resolve(projectDirectory, "device/" + targetScript);
        var legacy = $"# {profile.DeviceId}：仅离线工程和引脚配置支持。\n" +
            $"error \"{profile.DeviceId}: hardware identity is not verified; download/debug is disabled\"\n";
        if (!IsSupportedPath(profile, targetScript) || !File.Exists(path) || new FileInfo(path).Length > 64 * 1024 ||
            !string.Equals(Normalize(File.ReadAllText(path)), legacy, StringComparison.Ordinal))
        {
            throw new StudioXException("AG32_MAPPING_CONFIG", $"{profile.DeviceId} 下载配置已变化或器件包不匹配，请恢复匹配版本的器件包脚本。");
        }

        // 厂商手册给出 AG32 共用的 DEVICE_ID。容量与逻辑配置从板上读回，封装由工程所选料号确定。
        var address = profile.LogicImageAddress!.Value;
        return Canonical.Value[..Canonical.Value.IndexOf("proc studiox_check_target", StringComparison.Ordinal)] + FormattableString.Invariant($$"""
            proc studiox_check_target {} {
                if {[string first "read protection: on" [agrv options_read]] >= 0} {
                    error "AG32 read protection enabled; automatic unlock is not allowed"
                }
                set id [lindex [read_memory 0x03000100 32 1] 0]
                if {$id != 0x40200001} { error "Expected AG32 family device ID 0x40200001 for {{profile.DeviceId}}" }
                flash probe 0
                set bank [lindex [flash list] 0]
                if {[dict get $bank base] != 0x{{profile.FlashOrigin:x8}} || [dict get $bank size] != 0x{{profile.FlashBytes:x}}} {
                    error "Expected {{profile.DeviceId}} with {{profile.FlashBytes / 1024}} KiB physical Flash"
                }
                set logic [read_memory 0x81000030 32 2]
                if {[lindex $logic 0] != 0x{{address:x8}} || [lindex $logic 1] != 0x{{~address:x8}}} {
                    error "AG32 logic layout differs: {{profile.DeviceId}} requires uncompressed logic at 0x{{address:x8}}; no write performed"
                }
            }
            """) + "\n";
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\uFEFF');
}
