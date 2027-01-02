namespace StudioX.Engine;

using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>沿用 F1/F4 包内脚本，扩展系列由精确器件表和已核对的 OpenOCD 驱动生成。</summary>
internal static partial class Stm32DownloadCatalog
{
    internal sealed record Profile(string Id, string CmsisDefine, string Architecture, uint FlashOrigin, uint FlashBytes,
        uint RamOrigin, uint RamBytes, string TargetScript)
    {
        // 旧目录只包含 F1/F4。新系列的内核、浮点能力由器件资料明确给出。
        public string Core { get; init; } = Id.StartsWith("STM32F1", StringComparison.Ordinal) ? "Cortex-M3" : "Cortex-M4";
        public bool HasFpu { get; init; } = Id.StartsWith("STM32F4", StringComparison.Ordinal);
        public string GccCpu => Core == "Cortex-M0+" ? "cortex-m0plus" : Core.ToLowerInvariant();
    }
    private sealed record Catalog(Profile[] Devices);
    private static readonly Lazy<FrozenDictionary<string, Profile>> Data = new(() =>
    {
        using var stream = typeof(Stm32DownloadCatalog).Assembly.GetManifestResourceStream("StudioX.Engine.Resources.stm32-download.json")!;
        return JsonSerializer.Deserialize<Catalog>(stream, JsonStore.Options)!.Devices.ToFrozenDictionary(item => item.Id, StringComparer.Ordinal);
    });

    // CubeMX 的 Tx/Ux 等只省略温度等级。引脚和容量必须完整，不能用 (E-G) 等共享描述选型。
    [GeneratedRegex(@"^(STM32F[14][0-9]{2}[A-Z][0-9A-Z])(?:[A-Z][0-9X](?:TR)?)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex PartNumber();

    internal static Profile? FindProfile(string deviceId)
    {
        var match = PartNumber().Match(deviceId.ToUpperInvariant());
        if (!match.Success)
        {
            return CubeMxDeviceCatalog.Resolve(deviceId)?.Profile;
        }
        return Data.Value.GetValueOrDefault(match.Groups[1].Value);
    }

    // CMSIS 宏可能跨多个 Flash 容量共用。这里只查矛盾，绝不反向据此开放下载。
    [GeneratedRegex(@"^STM32[A-Z][0-9][0-9A-Z]{2}(?:x[0-9A-Z]|[A-Z]x)[AXQ]?\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CmsisMacro();

    internal static bool IsCmsisMacro(string name) => CmsisMacro().IsMatch(name);

    [GeneratedRegex(@"(?:^|\s)-mcpu=([a-zA-Z0-9-]+)(?:\+[^\s]*)?(?=\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex CpuOption();

    internal static void CheckCompileDefinitions(Profile expected, JsonElement target)
    {
        if (!target.TryGetProperty("compileGroups", out var groups))
        {
            return;
        }
        foreach (var group in groups.EnumerateArray())
        {
            if (group.TryGetProperty("compileCommandFragments", out var fragments))
            {
                foreach (var fragment in fragments.EnumerateArray())
                {
                    foreach (Match cpu in CpuOption().Matches(fragment.GetProperty("fragment").GetString()!))
                    {
                        if (cpu.Groups[1].Value.Equals(expected.GccCpu, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        throw new StudioXException("CUBEMX_TARGET_MISMATCH",
                            $"{expected.Id} 的内核为 {expected.Core}，CMake 使用了 {cpu.Value.Trim()}。请在 CubeMX 重新生成并核对编译参数。");
                    }
                }
            }
            if (!group.TryGetProperty("defines", out var definitions))
            {
                continue;
            }
            foreach (var definition in definitions.EnumerateArray())
            {
                var name = definition.GetProperty("define").GetString()!.Split('=', 2)[0];
                if (!name.Equals(expected.CmsisDefine, StringComparison.OrdinalIgnoreCase) && CmsisMacro().IsMatch(name))
                {
                    throw new StudioXException("CUBEMX_TARGET_MISMATCH",
                        $"当前 .ioc 选择 {expected.Id}，需要 {expected.CmsisDefine}，CMake 仍定义 {name}。请在 CubeMX 完成代码生成并核对目标后再编译。");
                }
            }
        }
    }

    public static DownloadConfiguration? Find(ProjectManifest project)
    {
        var profile = FindProfile(project.DeviceId);
        if (profile is null)
        {
            return null;
        }
        var definition = new OpenOcdDefinition("", [
            new("stlink", "ST-Link", "interface/stlink.cfg", "swd", 2000),
            new("cmsis-dap", "DAP-Link (CMSIS-DAP)", "interface/cmsis-dap.cfg", "swd", 2000),
            new("jlink", "J-Link", "interface/jlink.cfg", "swd", 2000)]);
        var device = new DeviceDefinition(project.DeviceId, project.DeviceId, profile.Architecture,
            profile.FlashOrigin, profile.FlashBytes, profile.RamOrigin, profile.RamBytes,
            CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId,
            ["-mcpu=" + profile.GccCpu, "-mthumb"], [profile.CmsisDefine], [], [], "", [], [], [], definition);
        return new(device, definition, new("stlink", 2000), profile.TargetScript);
    }
}
