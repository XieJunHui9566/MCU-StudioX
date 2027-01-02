namespace StudioX.Engine;

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using StudioX.Foundation;

/// <summary>只读已知的厂商字段，不跟随工程中保存的 SDK 绝对路径，不执行导出命令。</summary>
internal sealed class VendorProjectInspector(string root, string marker, string prefix, CancellationToken token)
{
    private readonly List<string> sources = [];
    private readonly List<string> builds = [];
    private readonly List<string> missing = [];
    private string? device;

    internal static async Task<VendorProjectInspection> InspectAsync(string root, string marker, CancellationToken token,
        bool configurationOnly = false)
    {
        var adapter = GraphicalProjectAdapter.FromFile(marker);
        if (adapter is null || adapter == GraphicalProjectAdapter.CubeMx)

        {
            throw new StudioXException("PROJECT_UNKNOWN", "无法识别此图形配置文件。");
        }
        var generator = adapter.Generator;
        var prefix = adapter.DevicePrefix;
        var reader = new VendorProjectInspector(root, marker, prefix, token);
        var bytes = await reader.ReadAsync(marker);
        string? warning = null;
        if (prefix == "GD32")
        {
            await reader.ReadGd32Async(bytes, configurationOnly);
        }
        else
        {
            if (prefix == "AT32")
            {
                var xml = ParseXml(bytes, marker);
                if (configurationOnly && xml.Root?.Element("ProjectInfomation") is { } settings)

                {
                    warning = CheckAt32Destination(root, settings);
                }
                foreach (var name in xml.Elements("Root").Elements("MCUInfo").Elements("MCUName"))

                {
                    reader.AddDevice(name.Value, marker);
                }
                if (reader.device is null)

                {
                    throw new StudioXException("VENDOR_DEVICE", $"{marker} 缺少 MCUInfo/MCUName，无法核对器件。");
                }
            }
            else
            {
                reader.ReadPy32(bytes);
            }
            if (!configurationOnly)

            {
                await reader.ReadBuildFilesAsync(prefix == "AT32"
                                    ? ["", "project/MDK_V5", "project/MDK_V4", "project/AT32_IDE", "project/IAR", "cmake/at32_workbench"]
                                    : ["", "MDK-ARM", "MDK", "EWARM", "GCC", ".eide"]);
            }
        }
        return new(generator, marker, reader.device!, reader.builds, reader.sources, reader.missing)
        {
            RegenerationWarning = warning
        };
    }

    private static string? CheckAt32Destination(string root, XElement settings)
    {
        // Work Bench 的原始字段拼作 ProjectInfomation。移机后 Location 可能仍指向旧副本。
        // 只比较文本，不访问配置内的目录，不把它作为启动或备份路径。
        var warnings = new List<string>();
        if (settings.Element("KeepUserCode")?.Value.Trim() is { } keep &&
            (keep == "0" || keep.Equals("false", StringComparison.OrdinalIgnoreCase)))

        {
            warnings.Add("AT32 Work Bench 未启用保留用户代码，重新生成可能清空用户区。");
        }
        var location = settings.Element("ProjectLocation")?.Value.Trim().Replace('\\', '/').TrimEnd('/');
        var name = settings.Element("ProjectName")?.Value.Trim();
        var current = Path.GetFullPath(root).Replace('\\', '/').TrimEnd('/');
        if (!string.IsNullOrEmpty(location) && !string.IsNullOrEmpty(name) &&
            !current.Equals(location + "/" + name, StringComparison.OrdinalIgnoreCase) &&
            !current.Equals(location, StringComparison.OrdinalIgnoreCase))

        {
            warnings.Add($"配置中记录的生成目录与当前工程不同。生成前请确认目标为 {current}，避免覆盖其他副本。");
        }
        return warnings.Count == 0 ? null : string.Join("\n", warnings);
    }

    private void ReadPy32(byte[] bytes)
    {
        // PY32Studio 1.0.9 的 v6 数据用 chip 保存选中的料号。平台、系列、容量均不能替代它。
        try
        {
            var offset = bytes is [0xef, 0xbb, 0xbf, ..] ? 3 : 0;
            using var document = JsonDocument.Parse(bytes.AsMemory(offset));
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object || json.EnumerateObject().Count(p => p.NameEquals("version")) != 1 ||
                !json.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var format) || format != 6)

            {
                throw new StudioXException("VENDOR_FORMAT", $"{marker} 仅支持检查 PY32Studio 的格式 6。");
            }
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in json.EnumerateObject())
            {
                if (property.Name is "chip" or "series" or "ramSize" or "flashSize" && !fields.Add(property.Name))

                {
                    throw new StudioXException("VENDOR_CONFLICT", $"{marker} 重复声明了 {property.Name}，请重新生成配置。");
                }
                if (property.NameEquals("chip"))

                {
                    AddDevice(property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()! : "", marker);
                }
            }
            // 不从 PY32F0xx 之类的通用名称推断子型号。明确的子系列须与 chip 一致。
            var family = json.TryGetProperty("series", out var series) && series.ValueKind == JsonValueKind.String
                ? series.GetString()?.Trim().ToUpperInvariant().TrimEnd('X') : null;
            if (device is not null && family is { Length: 8 or 9 } && Regex.IsMatch(family, @"^PY32[A-Z][0-9]{3}[A-Z]?$") &&
                !device.StartsWith(family, StringComparison.OrdinalIgnoreCase))

            {
                throw new StudioXException("VENDOR_CONFLICT", $"{marker} 的 series 与芯片料号 {device} 不一致。");
            }
            if (device is null)
            {
                throw new StudioXException("VENDOR_DEVICE", $"{marker} 没有提供 chip 料号。");
            }
        }
        catch (JsonException ex)
        {
            throw new StudioXException("VENDOR_FILE", $"无法解析 {marker} 的 PY32Studio 工程配置。{ex.Message}", ex);
        }
    }

    private async Task ReadGd32Async(byte[] bytes, bool configurationOnly)
    {
        // 仅解析 .gdc 文件头，忽略后续外设章节里用户自定义的同名字段。
        var header = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').Split('\n').TakeWhile(line => !line.TrimStart().StartsWith('[')).ToArray();
        if (!Values(header, "FileVersion").SequenceEqual(["1"]))

        {
            throw new StudioXException("VENDOR_FORMAT", $"{marker} 仅支持检查 GD32 Embedded Builder 的 FileVersion=1。");
        }
        foreach (var value in Values(header, "MCUPartNo"))
        {
            AddDevice(value, marker);
        }
        if (device is null)

        {
            throw new StudioXException("VENDOR_DEVICE", $"{marker} 缺少 GD32 的 MCUPartNo，无法核对器件。");
        }
        if (configurationOnly)
        {
            return;
        }
        const string prefs = ".settings/com.gigadevice.utils.prefs";
        if (File.Exists(PathBoundary.Resolve(root, prefs)))
        {
            var lines = Encoding.UTF8.GetString(await ReadAsync(prefs)).TrimStart('\uFEFF').Split('\n');
            foreach (var value in Values(lines, "mcu.target"))
            {
                AddDevice(value, prefs);
            }
        }
        const string cdt = ".cproject";
        if (File.Exists(PathBoundary.Resolve(root, cdt)))
        {
            builds.Add(cdt);
            var xml = ParseXml(await ReadAsync(cdt), cdt);
            foreach (var option in xml.Descendants("option").Where(item =>
                (string?)item.Attribute("superClass") == "com.gigadevice.mbs.arm.option.targetMcu.partNo"))

            {
                AddDevice((string?)option.Attribute("value") ?? "", cdt);
            }
            // 官方例程可以只带工程描述，由 Builder 在导入时补齐库和启动文件。
            // 只查已知的本地目录，不解析工作区变量、外部链接或来自工程的任意路径。
            var declared = xml.Descendants("sourceEntries").Elements("entry")
                .Where(entry => (string?)entry.Attribute("kind") == "sourcePath")
                .Select(entry => (string?)entry.Attribute("name")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in new[] { "firmware", "gcc_startup", "src", "inc", "ldscripts" })
            {
                if (declared.Contains(folder) && !Directory.Exists(PathBoundary.Resolve(root, folder)))
                {
                    missing.Add(folder);
                }
            }
        }
    }

    private static IEnumerable<string> Values(IEnumerable<string> lines, string key)
    {
        foreach (var line in lines)
        {
            var equals = line.IndexOf('=');
            if (equals > 0 && line[..equals].Trim() == key)
            {
                yield return line[(equals + 1)..].Trim();
            }
        }
    }

    private async Task ReadBuildFilesAsync(string[] folders)
    {
        foreach (var folder in folders)
        {
            var path = folder.Length == 0 ? root : PathBoundary.Resolve(root, folder);
            if (!Directory.Exists(path))
            {
                continue;
            }
            foreach (var file in Directory.EnumerateFiles(path))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(file);
                var mdk = name.EndsWith(".uvprojx", StringComparison.OrdinalIgnoreCase);
                if (!mdk && !name.EndsWith(".ewp", StringComparison.OrdinalIgnoreCase) &&
                    name is not ("Makefile" or ".cproject" or "CMakeLists.txt" or "eide.yml"))
                {
                    continue;
                }
                if (builds.Count >= 12)

                {
                    throw new StudioXException("PROJECT_AMBIGUOUS", "目录内包含过多导出工程，请选择单个工程的根目录。");
                }
                var relative = folder.Length == 0 ? name : folder + "/" + name;
                _ = PathBoundary.Resolve(root, relative);
                builds.Add(relative);
                if (!mdk)
                {
                    continue;
                }
                var xml = ParseXml(await ReadAsync(relative), relative);
                foreach (var target in xml.Elements("Project").Elements("Targets").Elements("Target")
                    .Elements("TargetOption").Elements("TargetCommonOption"))
                {
                    foreach (var part in target.Elements("Device"))
                    {
                        var id = part.Value.Trim();
                        // 雅特力 WK0007 的 Keil DFP 用 -AT32... 表示目标，只兼容已核对的厂商前缀。
                        if (prefix == "AT32" && target.Element("Vendor")?.Value == "ArteryTek" && id.StartsWith("-AT32", StringComparison.Ordinal))

                        {
                            id = id[1..];
                        }
                        AddDevice(id, relative);
                    }
                }
            }
        }
    }

    internal static bool IsDevice(string part, string prefix) =>
        part.Length is >= 7 and <= 64 && part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private void AddDevice(string value, string file)
    {
        var part = value.Trim();
        if (!IsDevice(part, prefix))

        {
            throw new StudioXException("VENDOR_DEVICE", $"{file} 中的器件字段与 {prefix} 工程不符，请核对配置和导出目标。");
        }
        if (device is not null && !SamePart(device, part))

        {
            throw new StudioXException("VENDOR_CONFLICT", $"{sources[0]} 声明 {device}，{file} 声明 {part}。请在厂商工具中统一目标并重新生成。");
        }
        device ??= part;
        if (!sources.Contains(file))
        {
            sources.Add(file);
        }
    }

    // 图形配置保留原始订货号。MDK 可能只写芯片型号，只对已核对的普冉器件允许包装形式不同。
    internal static bool SamePart(string declared, string? exported) =>
        declared.Equals(exported, StringComparison.OrdinalIgnoreCase) ||
        exported is not null && declared.StartsWith("PY32", StringComparison.OrdinalIgnoreCase) &&
        VendorPyHardware.SameKnownModel(declared, exported);

    private async Task<byte[]> ReadAsync(string file)
    {
        var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, file), 8 * 1024 * 1024, "VENDOR_FILE", token);
        return bytes.Length > 0 ? bytes : throw new StudioXException("VENDOR_FILE", $"{file} 为空，请确认工程已保存。");
    }

    internal static XDocument ParseXml(byte[] bytes, string file)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new StudioXException("VENDOR_FILE", $"无法解析 {file} 的工程配置。{ex.Message}", ex);
        }
    }
}
