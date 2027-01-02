namespace StudioX.Engine.Debugging;

using System.Security.Cryptography;
using StudioX.Foundation;

public static class HardwareDebugPreparer
{
    public static Task<HardwareDebugPreparation> PrepareAsync(string project, OpenOcdService downloads, CancellationToken token = default)
        => Task.Run(async () =>
        {
            var root = Path.GetFullPath(project);
            var manifest = await ProjectService.ReadAsync(root, token);
            if (manifest.Kind == ProjectKind.MicroPython)
            {
                throw MicroPythonProject.NativeOperationUnavailable();
            }
            if (manifest.Kind == ProjectKind.Zephyr)
            {
                throw ZephyrProjectService.RuntimeUnavailable();
            }
            if ((await ProjectBuildSettings.ReadAsync(root, token)).DebugInfo == CompilerDebugInfo.None)
            {
                throw new StudioXException("DEBUG_SYMBOLS", "当前工程选择了 -g0，不生成调试信息。请在工程编译参数中选择 -g2 或 -g3，重新编译并下载后调试。");
            }
            var configuration = await downloads.ConfigurationAsync(root, token) ?? throw new StudioXException("DEBUG_TARGET",
                manifest.Kind is ProjectKind.CubeMx or ProjectKind.Vendor ? OpenOcdService.UnavailableMessage(manifest) : "当前工程缺少调试配置。");
            _ = OpenOcdDebugPlanner.ResolveProbe(configuration);
            var prepared = await downloads.PrepareAsync(root, configuration.Options, token);
            if (prepared.Configuration.Device.Id != configuration.Device.Id || prepared.Configuration.Options != configuration.Options)
            {
                throw new StudioXException("DEBUG_STALE", "调试准备期间器件或烧录器配置发生变化，请重新启动调试。");
            }
            configuration = prepared.Configuration;
            if (prepared.Images.Any(snapshot => snapshot.Preview.Role == "pin-mapping"))
            {
                configuration = configuration with
                {
                    TargetScriptText = Ag32PinMappingTargetScript.RequireCompatible(root, configuration.OpenOcd.TargetScript)
                };
            }
            var receipt = await JsonStore.ReadAsync<BuildReceipt>(PathBoundary.Resolve(root, BuildReceipt.RelativePath), token);
            if (receipt.Project != manifest || receipt.ToolFingerprint != prepared.Tools.Fingerprint || receipt.Images.Length != 1 ||
                receipt.SourceStamp is null || receipt.SourceStamp != await DebugSourceStamp.ComputeAsync(root, token))
            {
                throw new StudioXException("DEBUG_STALE", "源码、构建脚本或编译参数已变化，请重新编译后调试。");
            }
            var image = receipt.Images[0];
            var snapshot = prepared.Images[0].Preview;
            if (image.RelativePath != snapshot.RelativePath || image.Format != snapshot.Format ||
                !string.Equals(image.Sha256, snapshot.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new StudioXException("DEBUG_STALE", "调试准备期间固件发生变化，请重新编译后调试。");
            }
            if (image.SymbolsPath is null || image.SymbolsSha256 is null)
            {
                throw new StudioXException("DEBUG_SYMBOLS", "缺少 ELF 调试凭据，请重新编译。");
            }
            // 厂商工程下载和源码调试必须来自同一份可执行 ELF，不接受旁路符号文件或另一目标的凭据。
            if ((manifest.Kind is ProjectKind.CubeMx or ProjectKind.Vendor || configuration.IsPy32Pack) && (image.Format != "elf" || image.SymbolsPath != image.RelativePath ||
                !image.SymbolsSha256.Equals(image.Sha256, StringComparison.OrdinalIgnoreCase)))
            {
                throw new StudioXException("DEBUG_SYMBOLS", "厂商工程的调试符号与下载 ELF 不一致，请重新编译。");
            }
            var bytes = await File.ReadAllBytesAsync(PathBoundary.Resolve(root, image.SymbolsPath), token);
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(image.SymbolsSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new StudioXException("DEBUG_SYMBOLS", "ELF 已变化，请重新编译。");
            }
            var imageByteCount = FirmwareImage.Validate(bytes, "elf", configuration.ImageDevice, out _,
                strictArmLayout: manifest.Vendor?.TargetName != null || configuration.IsPy32Pack, ramPools: configuration.RamPools);
            // 会话持有构建时校验过的独立符号文件；后续构建不能替换正在使用的 ELF。
            var directory = Path.GetDirectoryName(prepared.Image)!;
            var elf = Path.Combine(directory, "debug.elf");
            await File.WriteAllBytesAsync(elf, bytes, token);
            return new HardwareDebugPreparation(root, configuration, prepared.Tools, elf, Path.Combine(directory, "debug-session.log"))
            {
                BuildGuard = prepared.BuildGuard,
                ElfSha256 = image.SymbolsSha256,
                ImageByteCount = imageByteCount,
                PinMapping = prepared.Images.SingleOrDefault(snapshot => snapshot.Preview.Role == "pin-mapping")
            };
        }, token);
}
