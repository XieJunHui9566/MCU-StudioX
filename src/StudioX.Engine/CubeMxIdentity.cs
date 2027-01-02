namespace StudioX.Engine;

using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>导入、配置、下载和调试共用同一份 .ioc 解释，不用工程名、宏或链接脚本猜容量。</summary>
public sealed partial record CubeMxIdentity(string IocFile, string Name, string Device, bool? KeepUserCode)
{
    private static readonly string[] DeviceKeys = ["Mcu.CPN", "Mcu.UserName", "ProjectManager.DeviceId", "Mcu.Name"];

    public static string DescribeTarget(string device)
    {
        if (Stm32DownloadCatalog.FindProfile(device) is { } profile)
        {
            var scope = profile.Core == "Cortex-M33" ? "仅支持未开启 TrustZone、RDP 0 的普通单映像。" :
                CubeMxDeviceCatalog.Resolve(device) switch
                {
                    { Split: true } => "两段 Flash 不连续，请核对链接脚本中的第二段地址 0x08100000。",
                    { SelectableBanks: true } => "若使用后半段 Flash，链接布局必须与实板 DBANK 一致。",
                    _ => ""
                };
            return $"{profile.Id} · {profile.Core} · Flash {profile.FlashBytes / 1024} KiB · ST-Link、CMSIS-DAP 可下载和调试，J-Link 仅下载。调试需要带源码信息的 ELF。" + scope;
        }
        if (CubeMxDeviceCatalog.Resolve(device) is not { } entry)
        {
            return $"{device} 未匹配到明确的器件和容量。请核对 .ioc 完整料号，下载与调试不可用。";
        }
        var reason = entry.Block switch
        {
            "external" => "此器件需要外部存储器和板级下载配置",
            "multi" => "多核目标需要独立的核选择和映像配置",
            "driver" => "随附 OpenOCD 尚无已核验的安全下载配置",
            "flash" => "器件资料中的可写 Flash 范围不一致",
            _ => "尚未核实此订货型号的内存和内核配置"
        };
        return $"{entry.Id} · {entry.Core} · 标称 Flash {entry.FlashKiB} KiB。{reason}，下载与调试不可用。";
    }

    internal static async Task<CubeMxIdentity> ReadAsync(string root, CancellationToken token)
    {
        var files = Directory.EnumerateFiles(root, "*.ioc", SearchOption.TopDirectoryOnly).Take(2).ToArray();
        if (files.Length != 1)
        {
            throw new StudioXException("CUBEMX_IOC", "工程根目录需要恰好一个 CubeMX .ioc 文件。请等待生成完成后再试。");
        }
        var file = Path.GetFileName(files[0]);
        var path = PathBoundary.Resolve(root, file);
        if (new FileInfo(path).Length > 8 * 1024 * 1024)
        {
            throw new StudioXException("CUBEMX_IOC", $"{file} 超过 8 MiB，无法核对器件。");
        }
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var line in File.ReadLinesAsync(path, token))
        {
            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }
            var key = line[..separator].Trim();
            if (!DeviceKeys.Contains(key, StringComparer.OrdinalIgnoreCase) &&
                !key.Equals("ProjectManager.ProjectName", StringComparison.OrdinalIgnoreCase) &&
                !key.Equals("ProjectManager.KeepUserCode", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var value = line[(separator + 1)..].Trim();
            if (value.Length == 0)
            {
                continue;
            }
            if (value.Length > 256 || value.Any(char.IsControl) ||
                values.TryGetValue(key, out var previous) && !value.Equals(previous, StringComparison.OrdinalIgnoreCase))
            {
                throw new StudioXException("CUBEMX_IDENTITY", $"{file} 中的 {key} 无效或重复且不一致。");
            }
            values[key] = value;
        }
        var name = values.GetValueOrDefault("ProjectManager.ProjectName", Path.GetFileNameWithoutExtension(file));
        var parts = DeviceKeys.Where(values.ContainsKey).Select(key => values[key]).ToArray();
        if (string.IsNullOrWhiteSpace(name) || parts.Length == 0 ||
            parts.Any(value => !value.StartsWith("STM32", StringComparison.OrdinalIgnoreCase) || value.Length <= 5))
        {
            throw new StudioXException("CUBEMX_IDENTITY", $"{file} 中缺少有效的 STM32 器件或工程名称。");
        }

        // CPN 是订货号。旧版本可能只有 C8Tx 这样的选型标识和 C(8-B)Tx 这样的共享描述。
        // 只允许另一个字段补全明确的占位符，不能用低优先级字段替换一个目录外的具体料号。
        var device = parts[0];
        if (device.Contains('(') || device.EndsWith('x') && Stm32DownloadCatalog.FindProfile(device) is null)
        {
            device = parts.FirstOrDefault(part => Stm32DownloadCatalog.FindProfile(part) is not null) ?? device;
        }
        string? package = null;
        var reference = device;
        void CrossCheck(string part, bool matches, string? current)
        {
            if (!matches || current is not null && package is not null && current != package)
            {
                throw new StudioXException("CUBEMX_IDENTITY", $"{file} 的器件信息冲突（{reference} 与 {part}）。请在 CubeMX 核实型号并重新生成。");
            }
            if (current is not null)
            {
                reference = part;
                package = current;
            }
        }
        if (CubeMxDeviceCatalog.Resolve(device) is { } entry)
        {
            // 同一短型号可有多个封装。目录为短型号返回的首行只代表内存布局，不能据此推断封装。
            var shortId = entry.Id.Equals(device, StringComparison.OrdinalIgnoreCase);
            foreach (var part in parts)
            {
                if (entry.Id.Equals(part, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var other = entry.Selector.Equals(part, StringComparison.OrdinalIgnoreCase) ? entry :
                    shortId && part.Contains('(') ? CubeMxDeviceCatalog.ResolveSelector(entry.Id, part) :
                    CubeMxDeviceCatalog.Resolve(part);
                CrossCheck(part, other?.Id == entry.Id, other?.Part);
            }
        }
        else if (Stm32DownloadCatalog.FindProfile(device) is { } profile)
        {
            foreach (var part in parts)
            {
                var matches = Matches(part.ToUpperInvariant(), profile.Id, out var current);
                CrossCheck(part, matches, current);
            }
        }
        bool? keep = bool.TryParse(values.GetValueOrDefault("ProjectManager.KeepUserCode"), out var enabled) ? enabled : null;
        return new(file, name, device, keep);
    }

    // 比对引脚、容量和明确给出的封装。共享型号的括号只列出可选容量，不能单独作为下载依据。
    [GeneratedRegex(@"^(STM32F[14][0-9]{2}[A-Z])(?:([A-Z0-9])|\(([A-Z0-9](?:-[A-Z0-9])*)\))(?:([A-Z])[0-9X](?:TR)?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PartPattern();

    private static bool Matches(string part, string id, out string? package)
    {
        var match = PartPattern().Match(part);
        package = match.Groups[4].Success && match.Groups[4].Value != "X" ? match.Groups[4].Value : null;
        return match.Success && match.Groups[1].Value == id[..10] &&
            (match.Groups[2].Value == id[10..] || match.Groups[2].Value == "X" || match.Groups[3].Value.Contains(id[10]));
    }
}
