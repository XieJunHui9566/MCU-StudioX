namespace StudioX.Engine;

using System.Security.Cryptography;
using StudioX.Foundation;

public sealed partial class OpenOcdService
{
    private async Task<(DownloadImagePreview Preview, byte[] Bytes)?> ValidatePinMappingImageAsync(
        string root, ProjectManifest project, DownloadConfiguration configuration, CancellationToken token)
    {
        if (project.PinMapping is null && project.Logic is null)
        {
            return null;
        }
        var profile = RequirePinMappingTarget(configuration);
        _ = Ag32PinMappingTargetScript.RequireCompatible(root, profile, configuration.OpenOcd.TargetScript);
        var mapping = project.Logic is not null
            ? await new Hdl.Ag32NativeBuildService(catalog).RequireImageAsync(root, token)
            : await new Ag32PinMappingBuildService(catalog).RequireImageAsync(root, token);
        var bytes = await File.ReadAllBytesAsync(mapping.Path, token);
        if (bytes.Length == 0 || bytes.Length > profile.LogicReserveBytes || mapping.FlashAddress != profile.LogicImageAddress ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), mapping.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StudioXException("AG32_MAPPING_IMAGE_CHANGED", "引脚映射镜像已变化，请重新编译后下载。");
        }
        return (new(Path.GetRelativePath(root, mapping.Path).Replace('\\', '/'), "bin", mapping.Sha256,
            bytes.LongLength, mapping.FlashAddress, "pin-mapping"), bytes);
    }

    /// <summary>MCU 与基础映射共同写入，保留现有逻辑区地址和所有选项字节。</summary>
    public static string[] CreatePinMappingArguments(string projectDirectory, DownloadConfiguration configuration,
        DownloadOptions options, ResolvedToolset tools, IReadOnlyList<DownloadImageSnapshot> images)
    {
        configuration = Ag32ProbeConfiguration.Normalize(configuration);
        options = Ag32ProbeConfiguration.NormalizeOptions(configuration.Device, options);
        var profile = RequirePinMappingTarget(configuration);
        if (images.Count != 2 || images[0].Preview.Role != "application" || images[1].Preview.Role != "pin-mapping" ||
            images[0].Preview.Address != profile.FlashOrigin || images[0].Preview.Format != "bin" ||
            images[0].Preview.Bytes <= 0 || images[0].Preview.Bytes > profile.ApplicationFlashBytes ||
            images[1].Preview.Address != profile.LogicImageAddress || images[1].Preview.Format != "bin" ||
            images[1].Preview.Bytes <= 0 || images[1].Preview.Bytes > profile.LogicReserveBytes ||
            images.Any(image => image.VerificationBytes != (ulong)image.Preview.Bytes))
        {
            throw new StudioXException("AG32_MAPPING_LAYOUT", $"{profile.DeviceId} 下载布局必须为前 {profile.ApplicationFlashBytes / 1024} KiB MCU 应用和末尾 {profile.LogicReserveBytes / 1024} KiB 逻辑镜像。");
        }
        var target = Ag32PinMappingTargetScript.RequireCompatible(projectDirectory, profile, configuration.OpenOcd.TargetScript);
        var arguments = CreateArgumentsCore(projectDirectory, configuration with
        {
            TargetScriptText = target
        }, options, tools, images[0].Path, "bin");
        // 沿用同一目标脚本的身份、容量、读保护和逻辑地址检查；不用会改选项字节的 write_fpga_config。
        // 标记放在固定 init 边界，失败时才能证明尚未触及任何映像写入。
        var operation = $"echo {OpenOcdDownloadDiagnostics.ConnectionBegin}; init; echo {OpenOcdDownloadDiagnostics.ConnectionReady}; reset halt; studiox_check_target; ";
        foreach (var image in images)
        {
            var path = TclString(image.Path.Replace('\\', '/'));
            var address = $"0x{image.Preview.Address:x8}";
            var marker = image.Preview.Role == "application" ? "APPLICATION" : "PIN_MAPPING";
            operation += $"echo STUDIOX_VERIFY_{marker}_BEGIN; echo {OpenOcdDownloadDiagnostics.FlashWriteBegin}; echo [flash write_image erase {path} {address} bin]; "
                + $"echo [verify_image {path} {address} bin]; echo STUDIOX_VERIFY_{marker}_END; ";
        }
        // 复位后逻辑控制器重新读取 Flash 配置，GPIO 才会使用本次新映射。
        operation += "reset run; echo STUDIOX_DOWNLOAD_VERIFIED; shutdown";
        arguments[^1] = operation;
        return arguments;
    }

    private static Ag32DeviceProfile RequirePinMappingTarget(DownloadConfiguration configuration)
    {
        var profile = Ag32DeviceCatalog.Find(configuration.Device.Id);
        if (profile is null || !profile.Matches(configuration.Device) ||
            configuration.OpenOcd.ApplicationFlashBytes != profile.ApplicationFlashBytes ||
            configuration.TargetScriptText is not null || !Ag32PinMappingTargetScript.IsSupportedPath(profile, configuration.OpenOcd.TargetScript) ||
            configuration.OpenOcd.TargetScript != configuration.Device.OpenOcd?.TargetScript ||
            configuration.OpenOcd.Probes.Count is < 1 or > 2 || !configuration.OpenOcd.Probes.All(Ag32ProbeConfiguration.IsSupportedProbe))
        {
            throw new StudioXException("AG32_MAPPING_TARGET", $"{configuration.Device.Id} 下载需要匹配的 AG32 器件包、DAP / J-Link SWD 和该型号的未压缩逻辑布局。");
        }
        return profile;
    }
}
