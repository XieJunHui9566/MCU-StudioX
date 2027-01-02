namespace StudioX.Engine;

using System.Security.Cryptography;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>原生包锁定容量组，实物绑定锁定完整型号，链接结果只可缩小应用窗口。</summary>
internal static class Py32PackTarget
{
    private static uint FlashBytes(string id) => id switch
    {
        "PY32F003x6" or "PY32F030x6" => 32 * 1024,
        "PY32F030x7" => 48 * 1024,
        "PY32F003x8" or "PY32F030x8" or "PY32F031x8" => 64 * 1024,
        _ => 0
    };

    internal static bool IsGroup(string id) => FlashBytes(id) != 0;
    internal static bool Matches(string pack, string id) =>
        IsGroup(id) && pack == "puya." + id[..8].ToLowerInvariant();

    internal static bool Supports(ProjectManifest project) =>
        project.Kind == ProjectKind.Pack && Matches(project.PackId, project.DeviceId) &&
        project.ToolsetId == CubeMxImportService.ToolsetId && project.ToolsetVersion == CubeMxImportService.ToolsetVersion &&
        project.CompilerId == CubeMxImportService.CompilerId && project.Vendor is null &&
        project.PinMapping is null && project.Logic is null && project.Espressif is null;

    internal static DownloadConfiguration? Find(DeviceDefinition device)
    {
        if (!IsGroup(device.Id) || device.OpenOcd != null || device.Architecture != "arm" ||
            device.ToolsetId != CubeMxImportService.ToolsetId || device.ToolsetVersion != CubeMxImportService.ToolsetVersion ||
            device.CompilerId != CubeMxImportService.CompilerId || device.CpuFlags is not ["-mcpu=cortex-m0plus", "-mthumb"] ||
            device.Defines is not [var macro] || macro != device.Id ||
            device.FlashOrigin != 0x08000000 || device.FlashBytes != FlashBytes(device.Id) ||
            device.RamOrigin != 0x20000000 || device.RamBytes != device.FlashBytes / 8)

        {
            return null;
        }
        var target = device with
        {
            OpenOcd = VendorPyHardware.Definition(device.FlashBytes)
        };
        return VendorPyHardware.Configuration(target) with
        {
            IsPy32Pack = true
        };
    }

    internal static DownloadConfiguration Select(DownloadConfiguration configuration, string? model, string data)
    {
        if (model != null)
        {
            var group = configuration.Device.Id;
            var device = configuration.Device with
            {
                Id = model,
                DisplayName = $"{model} · {group}"
            };
            if (VendorPyHardware.CapacityGroup(model) != group || VendorPyHardware.DebugTarget(device) is null)

            {
                throw new StudioXException("PY32_BINDING", "绑定的芯片与当前器件包不匹配，请核对实物后重新绑定。");
            }
            configuration = VendorPyHardware.Configuration(device) with
            {
                IsPy32Pack = true
            };
        }
        return configuration with
        {
            VendorDriver = VendorOpenOcd.Py32(data)
        };
    }

    internal const string LinkMap = ".build/firmware.map";
    internal const string Executable = ".build/firmware.elf";

    internal static async Task<bool> MatchesMapAsync(FileStream map, string digest, CancellationToken token) =>
        map.Length <= 128 * 1024 * 1024 && Convert.ToHexString(await SHA256.HashDataAsync(map, token)) == digest;

    internal static async Task<bool> CanReuseLinkAsync(string root, ProjectManifest project, string receiptPath, CancellationToken token)
    {
        // ld 的 -Map 是副产物，Ninja 不会因其缺失或被替换而重链。不能对未重建的陌生文件重新签发凭据。
        if (!File.Exists(receiptPath))
        {
            return false;
        }
        try
        {
            var previous = await JsonStore.ReadBoundedAsync<BuildReceipt>(receiptPath, 16 * 1024 * 1024, "PY32_RECEIPT", token);
            if (previous.Project != project || previous.Images is not [{ RelativePath: Executable, Format: "elf" } image] ||
                previous.AnalysisInputs is null || !previous.AnalysisInputs.TryGetValue(LinkMap, out var digest))

            {
                return false;
            }
            await using var elf = File.OpenRead(PathBoundary.Resolve(root, Executable));
            await using var map = File.OpenRead(PathBoundary.Resolve(root, LinkMap));
            return elf.Length <= 64 * 1024 * 1024 && Convert.ToHexString(await SHA256.HashDataAsync(elf, token)) == image.Sha256 &&
                await MatchesMapAsync(map, digest, token);
        }
        catch (Exception ex) when (ex is FileNotFoundException or System.Text.Json.JsonException or StudioXException { Code: "PY32_RECEIPT" })
        {
            return false;
        }
    }

    internal static async Task<LegacyMdkPartition> ApplicationAsync(string root, DeviceDefinition device,
        BuildReceipt receipt, CancellationToken token)
    {
        static StudioXException Invalid(Exception? cause = null) => new("PY32_LAYOUT",
            "请按 F7 重新编译并核对 PY32 的 ELF、MAP 及链接脚本。仅支持从主 Flash 起始地址开始的单一应用区和片内 RAM。", cause);
        if (receipt.Images is not [{ RelativePath: Executable, Format: "elf" } image] ||
            image.SymbolsPath != image.RelativePath || image.SymbolsSha256 != image.Sha256 ||
            receipt.AnalysisInputs is null || !receipt.AnalysisInputs.TryGetValue(LinkMap, out var digest))

        {
            throw Invalid();
        }
        try
        {
            var path = PathBoundary.Resolve(root, LinkMap);
            await using var lease = File.OpenRead(path);
            if (!await MatchesMapAsync(lease, digest, token))

            {
                throw Invalid();
            }
            var regions = await BuildMemoryAnalyzer.AnalyzeAsync(PathBoundary.Resolve(root, image.RelativePath), path, token);
            var flash = regions.FirstOrDefault(r => r.Origin == device.FlashOrigin);
            var ram = regions.FirstOrDefault(r => r.Origin == device.RamOrigin);
            if (regions.Count != 2 || flash is null || ram is null || flash.Capacity > device.FlashBytes ||
                ram.Capacity == 0 || ram.Capacity > device.RamBytes)

            {
                throw Invalid();
            }
            // 三个系列 SDK 的 FLASH_SECTOR_SIZE 均为 4 KiB。末尾不够一扇区时，不能擦到用户的保留区。
            const uint sector = 4096;
            var bytes = (uint)flash.Capacity / sector * sector;
            if (bytes == 0)
            {
                throw Invalid();
            }
            return new(device.FlashOrigin, bytes, device.RamOrigin, (uint)ram.Capacity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
        {
            throw Invalid(ex);
        }
    }
}
