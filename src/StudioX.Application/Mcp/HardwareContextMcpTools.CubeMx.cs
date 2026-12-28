namespace StudioX.Application.Mcp;

using System.Globalization;
using StudioX.Engine;
using StudioX.Foundation;

internal sealed partial class HardwareContextMcpTools
{
    private async Task<(object Device, object Settings)> ReadCubeAsync(ProjectManifest project, CancellationToken token)
    {
        var path = PathBoundary.Resolve(Project, project.CubeMx!.IocFile);
        // 在同一只读租约内核对身份、解析时钟与引脚。下载器配置不影响芯片身份，读取期间不允许替换 .ioc。
        await using var input = File.OpenRead(path);
        if (input.Length > 8 * 1024 * 1024)
        {
            throw new StudioXException("CUBEMX_IOC", "CubeMX 配置超出大小限制。");
        }
        var modified = File.GetLastWriteTimeUtc(path);
        var identity = await CubeMxImportService.EnsureCurrentAsync(Project, project, token).ConfigureAwait(false);
        using var reader = new StreamReader(input);
        var settings = await CubeSettingsAsync(identity, reader, token).ConfigureAwait(false);
        if (modified != File.GetLastWriteTimeUtc(path))
        {
            throw new StudioXException("CUBEMX_CHANGED", "读取期间 CubeMX 工程发生变化。");
        }
        if (identity.DeclaredMemory() is not { } memory)

        {
            return (new
            {
                status = "unverified",
                deviceId = Id(identity.Device),
                identity.KeepUserCode
            }, settings);
        }
        return (new
        {
            status = "declared",
            architecture = Id(memory.Architecture),
            deviceId = Id(identity.Device),
            // 非连续或可切换布局不暴露可被误解为一段连续可写空间的起始地址。
            flash = new
            {
                origin = memory.FlashLayout == null ? $"0x{memory.FlashOrigin:X8}" : null,
                bytes = memory.FlashBytes,
                layout = memory.FlashLayout
            },
            ram = memory.RamBytes == 0 ? null : new
            {
                origin = $"0x{memory.RamOrigin:X8}",
                bytes = memory.RamBytes
            }
        }, settings);
    }

    private static async Task<object> CubeSettingsAsync(CubeMxIdentity identity, StreamReader reader, CancellationToken token)
    {
        // 仅读取已知数值字段及 PA0.Signal 形式的物理引脚。注释、标签、工程自定义文本不进入结果。
        var frequencies = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var signals = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            token.ThrowIfCancellationRequested();
            var equals = line.IndexOf('=');
            if (equals < 1 || equals > 40)
            {
                continue;
            }
            var key = line[..equals].Trim();
            if (key is "RCC.SYSCLKFreq_VALUE" or "RCC.HCLKFreq_Value" or "RCC.APB1Freq_Value" or "RCC.APB2Freq_Value")
            {
                if (!int.TryParse(line.AsSpan(equals + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var hz)
                    || hz < 1 || !frequencies.TryAdd(key, hz))

                {
                    return new
                    {
                        status = "invalid"
                    };
                }
            }
            else if (key.Length is 10 or 11 && key[0] == 'P' && key[1] is >= 'A' and <= 'Z' &&
                key.EndsWith(".Signal", StringComparison.Ordinal) &&
                int.TryParse(key.AsSpan(2, key.Length - 9), NumberStyles.None, CultureInfo.InvariantCulture, out var pin) &&
                pin <= 15 && Id(line[(equals + 1)..].Trim()) is { } signal)
            {
                if (!signals.TryAdd(key[..^7], signal))
                {
                    return new
                    {
                        status = "invalid"
                    };
                }
            }
        }
        int? Frequency(string key) => frequencies.TryGetValue(key, out var hz) ? hz : null;
        return new
        {
            status = "saved",
            identity.KeepUserCode,
            clock = new
            {
                status = frequencies.Count > 0 ? "configured" : "unknown",
                sysHz = Frequency("RCC.SYSCLKFreq_VALUE"),
                hclkHz = Frequency("RCC.HCLKFreq_Value"),
                apb1Hz = Frequency("RCC.APB1Freq_Value"),
                apb2Hz = Frequency("RCC.APB2Freq_Value")
            },
            pinMuxVerified = false,
            knownPinCount = signals.Count,
            truncated = signals.Count > 48,
            pins = signals.Take(48).Select(item => new { pin = item.Key, signal = item.Value })
        };
    }
}
