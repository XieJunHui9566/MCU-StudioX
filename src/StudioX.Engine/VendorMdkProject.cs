namespace StudioX.Engine;

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using StudioX.Foundation;

/// <summary>读取厂商导出的单目标 MDK 工程。只取可映射到 GCC 的输入，不执行 Keil 或工程命令。</summary>
internal static class VendorMdkProject
{
    internal static async Task<VendorBuildPlan> ReadAsync(string root, VendorProjectInspection inspection, CancellationToken token)
    {
        var mdk = inspection.BuildFiles.Where(path => path.EndsWith(".uvprojx", StringComparison.OrdinalIgnoreCase)).ToArray();
        var artery = inspection.Generator == "AT32 Work Bench";
        if (artery)
        {
            var cmake = inspection.BuildFiles.Contains("cmake/at32_workbench/CMakeLists.txt");
            var make = inspection.BuildFiles.Contains("Makefile");
            if (mdk.Length + (cmake ? 1 : 0) + (make ? 1 : 0) > 1)

            {
                throw Unsupported("同时发现多个 AT32 构建目标，请只保留一套 Work Bench 的 CMake、Makefile 或 MDK5 描述。");
            }
            if (cmake)
            {
                return await VendorAtCMake.ReadAsync(root, inspection, token);
            }
            if (make)
            {
                return await VendorAtMakefile.ReadAsync(root, inspection, token);
            }
            if (mdk.Length == 0)
            {
                throw Unsupported("请用 AT32 Work Bench 生成标准 GCC CMake、Makefile 或单目标 MDK5 工程。");
            }
        }
        if (mdk.Length != 1)

        {
            throw Unsupported("请选择只包含一个 MDK5 .uvprojx 的完整代码工程，并在工程内保留 GCC 启动文件和链接脚本。");
        }
        var project = mdk[0];
        var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, project), 8 * 1024 * 1024, "VENDOR_FILE", token);
        var xml = VendorProjectInspector.ParseXml(bytes, project);
        var targets = xml.Elements("Project").Elements("Targets").Elements("Target").ToArray();
        if (targets.Length != 1 || xml.Descendants("RTE").Elements().Elements().Any())

        {
            throw Unsupported("仅支持不依赖外部 RTE 组件的单目标 MDK5 工程。");
        }
        var target = targets[0];
        var options = target.Element("TargetOption");
        var arm = options?.Element("TargetArmAds");
        var common = options?.Element("TargetCommonOption");
        var device = common?.Element("Device")?.Value.Trim();
        if (artery && common?.Element("Vendor")?.Value == "ArteryTek" && device?.StartsWith("-AT32", StringComparison.Ordinal) == true)

        {
            device = device[1..];
        }
        if (!VendorProjectInspector.SamePart(inspection.DeclaredDevice, device))

        {
            throw new StudioXException("VENDOR_CONFLICT", $"{project} 缺少目标或与 {inspection.DeclaredDevice} 不符。");
        }
        if (common is null || arm is null)
        {
            throw Unsupported("MDK 工程缺少 ARM 目标配置。");
        }
        if (common.Descendants().Any(e => e.Name.LocalName is "RunUserProg1" or "RunUserProg2" && e.Value.Trim() == "1") ||
            arm.Element("LDads")?.Element("useFile")?.Value == "1" ||
            arm.Descendants().Any(e => e.Name.LocalName is "MiscControls" or "Misc" or "Undefine" or "ScatterFile" &&
                !string.IsNullOrWhiteSpace(e.Value)))

        {
            throw Unsupported("MDK 目标含用户命令、额外控制参数或分散加载配置，请先导出标准工程。");
        }

        var cpuText = common.Element("Cpu")?.Value ?? "";
        // Work Bench 的 F421 模板将 IROM 长度写成 0x 10000。只允许去除前缀后的水平空白，
        // MDK 目标表中的独立地址与容量、GCC 链接脚本仍分别核对。
        if (artery)
        {
            cpuText = Regex.Replace(cpuText, @"\b0[xX][ \t]+(?=[0-9a-fA-F])", "0x");
        }
        var (cpu, flash, ram) = ReadCpu(cpuText, arm.Element("ArmAdsMisc"));
        if (!artery)
        {
            await CheckPyMemoryAsync(root, inspection.ConfigurationFile, flash.Size, ram.Size, token);
        }
        var controls = arm.Element("Cads")?.Element("VariousControls");
        var defines = (controls?.Element("Define")?.Value ?? "").Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var directory = Path.GetDirectoryName(project)!.Replace('\\', '/');
        var includes = (controls?.Element("IncludePath")?.Value ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(path => Resolve(root, directory, path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var sources = new List<string>();
        string? startup = null;
        foreach (var group in target.Elements("Groups").Elements("Group"))
        {
            if (!Included(group.Element("GroupOption")))
            {
                continue;
            }
            foreach (var file in group.Elements("Files").Elements("File"))
            {
                token.ThrowIfCancellationRequested();
                if (!Included(file.Element("FileOption")))
                {
                    continue;
                }
                var path = file.Element("FilePath")?.Value ?? "";
                var extension = Path.GetExtension(path).ToLowerInvariant();
                var type = file.Element("FileType")?.Value;
                if (type == "5" || extension is ".h" or ".inc" or ".txt" or ".md" or ".svd")
                {
                    continue;
                }
                var relative = Resolve(root, directory, path);
                if (extension == ".c" && type == "1")
                {
                    sources.Add(relative);
                }
                else if (extension == ".s" && type == "2" && startup is null &&
                    Path.GetFileName(relative).StartsWith("startup_", StringComparison.OrdinalIgnoreCase))
                {
                    startup = relative;
                }
                else
                {
                    throw Unsupported($"无法将 MDK 输入 {path} 映射到 GCC，请核对汇编、库和文件类型。");
                }
            }
        }
        if (startup is null)
        {
            throw Unsupported("MDK 目标缺少唯一的 startup_*.s 启动文件。");
        }
        CheckTarget(inspection.DeclaredDevice, startup, defines);
        var folders = GccFolders(root, includes, artery).ToArray();
        var fileName = Path.GetFileName(startup);
        var startupPaths = folders.Select(folder => Join(folder, fileName)).Prepend(startup).Distinct(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();
        foreach (var path in startupPaths)
        {
            if (File.Exists(PathBoundary.Resolve(root, path)) && await IsGccStartupAsync(root, path, cpu[0], token))

            {
                candidates.Add(path);
            }
        }
        // 有些生成器只提供 MDK 启动文件。仅在缺少 GNU 配套文件时转换；
        // 已找到但布局不一致的 .ld 或多份候选仍须报错，不能借转换绕过核对。
        if (candidates.Count > 1 || candidates.Count == 0 && !File.Exists(PathBoundary.Resolve(root, startup)))

        {
            throw Unsupported($"工程内需要唯一匹配的 GCC 版 {fileName}，不能用 Keil ARMASM 文件代替。");
        }
        var linker = FindLinker(root, folders, flash, ram, token);
        if (candidates.Count == 0 || linker is null)
        {
            return await ConvertStartupAsync();
        }
        sources.Add(candidates[0]);
        return new(Entry(sources), linker, [.. sources], includes, defines, cpu, flash.Origin, flash.Size, ram.Origin, ram.Size)
        {
            GccStartup = candidates[0]
        };

        async Task<VendorBuildPlan> ConvertStartupAsync()
        {
            if (await LegacyMdkReader.ListAsync(root, project, token) is not [var selected] ||
                !VendorProjectInspector.SamePart(inspection.DeclaredDevice, selected.Device))

            {
                throw new StudioXException("VENDOR_CONFLICT", "转换时 MDK 目标已变化。");
            }
            var converted = await LegacyMdkService.ConvertAsync(root, selected, token);
            if ((converted.FlashOrigin, converted.FlashBytes, converted.RamOrigin, converted.RamBytes) !=
                (flash.Origin, flash.Size, ram.Origin, ram.Size) || !converted.CpuFlags.SequenceEqual(cpu))

            {
                throw new StudioXException("VENDOR_CONFLICT", "MDK 链接窗口或 CPU 配置与图形工程不一致。");
            }
            return converted;
        }
    }

    private static bool Included(XElement? options)
    {
        if (options?.Element("CommonProperty")?.Element("IncludeInBuild")?.Value.Trim() == "0")
        {
            return false;
        }
        if (options?.Descendants().Any(e => e.Name.LocalName is "Define" or "Undefine" or "IncludePath" or "MiscControls" &&
            !string.IsNullOrWhiteSpace(e.Value)) == true)

        {
            throw Unsupported("MDK 文件或分组含单独的宏、包含目录或编译参数，无法无损合并到目标设置。");
        }
        return true;
    }

    internal static void CheckTarget(string device, string startup, string[] defines)
    {
        // Work Bench 会让若干子系列共用向量表，如 startup_at32f402_405.s 和 startup_at32f45x.s。
        // PY32 的启动文件通常为 startup_py32f030xx.s；封装和容量仍须由配置与链接表交叉核对。
        var stem = Path.GetFileNameWithoutExtension(startup).ToUpperInvariant();
        var match = Regex.Match(stem, @"^STARTUP_((?:AT|PY)32[A-Z]+)([0-9][A-Z0-9_]+)$");
        var prefix = match.Groups[1].Value;
        if (!match.Success || !device.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !match.Groups[2].Value.Split('_').Any(MatchesSeries))

        {
            throw new StudioXException("VENDOR_CONFLICT", $"启动文件 {startup} 与 {device} 的系列不一致或无法确认。");
        }
        var artery = device.StartsWith("AT32", StringComparison.OrdinalIgnoreCase);
        var targetDefine = device.Replace('-', '_').ToUpperInvariant();
        if (artery && !defines.Any(d => d.Split('=', 2)[0].Equals(targetDefine, StringComparison.Ordinal)))

        {
            throw new StudioXException("VENDOR_CONFLICT", $"编译宏中缺少当前雅特力料号 {targetDefine}，请核对大小写。");
        }
        foreach (var define in defines)
        {
            var family = Regex.Match(define, @"^(?:AT|PY)32[A-Z]+\d{3}", RegexOptions.IgnoreCase);
            if (family.Success && !device.StartsWith(family.Value, StringComparison.OrdinalIgnoreCase))

            {
                throw new StudioXException("VENDOR_CONFLICT", $"编译宏 {define} 与 {device} 的系列不一致。");
            }
            var symbol = define.Split('=', 2)[0];
            if (artery && Regex.IsMatch(symbol, @"^AT32[A-Z]+\d{3,4}[A-Z]?[A-Z][A-Z0-9][A-Z]\d(?:_\d+R?)?$", RegexOptions.IgnoreCase) &&
                !targetDefine.Equals(symbol, StringComparison.OrdinalIgnoreCase))

            {
                throw new StudioXException("VENDOR_CONFLICT", $"目标同时声明了不同的雅特力料号 {define} 和 {device}。");
            }
        }

        bool MatchesSeries(string part)
        {
            if (part.Length < 3 || prefix.Length + part.Length > device.Length)
            {
                return false;
            }
            // AT32 的系列名可能含后缀（如 407 与 407E）。共享向量表时也要完整匹配系列，
            // 余下四位才是封装、容量等字段，末尾还可带 -7、-7R 等型号后缀。
            if (prefix.StartsWith("AT32", StringComparison.Ordinal) &&
                !Regex.IsMatch(device[(prefix.Length + part.Length)..], @"^[A-Z][A-Z0-9][A-Z]\d(?:-\d+R?)?$", RegexOptions.IgnoreCase))

            {
                return false;
            }
            for (var i = 0; i < part.Length; i++)

            {
                if (part[i] != 'X' && part[i] != char.ToUpperInvariant(device[prefix.Length + i]))
                {
                    return false;
                }
            }
            return true;
        }
    }

    internal static void ValidateAtFlags(string[] flags)
    {
        // F415/F421 等无硬件浮点的官方模板也可能声明 -mfpu，但 ABI 必须是 soft。
        if (flags.Where(flag => flag != "-mthumb").ToArray() is not
            (["-mcpu=cortex-m0plus"] or ["-mcpu=cortex-m4", "-mfloat-abi=soft"] or
             ["-mcpu=cortex-m4", "-mfpu=fpv4-sp-d16", "-mfloat-abi=soft" or "-mfloat-abi=hard"]))

        {
            throw Unsupported("AT32 工程的内核、浮点单元或浮点 ABI 与标准导出模板不符。");
        }
    }

    private readonly record struct Region(uint Origin, uint Size);

    private static (string[] Cpu, Region Flash, Region Ram) ReadCpu(string cpu, XElement? ads)
    {
        Region Memory(string name)
        {
            var matches = Regex.Matches(cpu, $@"\b{name}\(\s*(0x[0-9a-f]+)\s*,\s*(0x[0-9a-f]+)\s*\)", RegexOptions.IgnoreCase);
            if (matches.Count != 1)
            {
                throw Unsupported($"MDK Cpu 缺少唯一的 {name} 地址与容量。");
            }
            var value = new Region(Hex(matches[0].Groups[1].Value), Hex(matches[0].Groups[2].Value));
            foreach (var entry in ads?.Descendants(name) ?? [])

            {
                if (Hex(entry.Element("StartAddress")?.Value) != value.Origin || Hex(entry.Element("Size")?.Value) != value.Size)

                {
                    throw new StudioXException("VENDOR_CONFLICT", $"MDK {name} 与 Cpu 声明的内存区域不一致。");
                }
            }
            return value;
        }
        if (Regex.IsMatch(cpu, @"\b(IROM2|IRAM2|EBIG)\b", RegexOptions.IgnoreCase))

        {
            throw Unsupported("暂不支持 MDK 多内存区或大端目标。");
        }
        var core = Regex.Match(cpu, @"\bCPUTYPE\(""([^""]+)""\)", RegexOptions.IgnoreCase).Groups[1].Value.ToLowerInvariant();
        var fpu = Regex.IsMatch(cpu, @"\bFPU2\b", RegexOptions.IgnoreCase);
        var vp = ads?.Element("RvdsVP")?.Value;
        string[] flags = (core, fpu, vp) switch
        {
            ("cortex-m0+" or "cortex-m0plus", false, "0" or null) => ["-mcpu=cortex-m0plus", "-mthumb"],
            ("cortex-m4", false, "0" or null) => ["-mcpu=cortex-m4", "-mthumb", "-mfloat-abi=soft"],
            ("cortex-m4", true, "2") => ["-mcpu=cortex-m4", "-mthumb", "-mfpu=fpv4-sp-d16", "-mfloat-abi=hard"],
            _ => throw Unsupported("MDK 的 CPU 或浮点配置不受支持，请核对 Cpu 和 RvdsVP。")
        };
        return (flags, Memory("IROM"), Memory("IRAM"));
    }

    private static uint Hex(string? text) =>
        text is not null && text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)
            ? value : throw Unsupported("工程内存字段需要十六进制值。");

    private static async Task CheckPyMemoryAsync(string root, string marker, uint flash, uint ram, CancellationToken token)
    {
        var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, marker), 8 * 1024 * 1024, "VENDOR_FILE", token);
        using var config = JsonDocument.Parse(bytes.AsMemory(bytes is [0xef, 0xbb, 0xbf, ..] ? 3 : 0));
        foreach (var field in config.RootElement.EnumerateObject())
        {
            if (field.Name is not ("flashSize" or "ramSize"))
            {
                continue;
            }
            if (field.Value.ValueKind != JsonValueKind.String || Hex(field.Value.GetString()) != (field.Name == "flashSize" ? flash : ram))

            {
                throw new StudioXException("VENDOR_CONFLICT", $"PY32Studio 的 {field.Name} 与 MDK 目标不一致。");
            }
        }
    }

    private static IEnumerable<string> GccFolders(string root, string[] includes, bool artery)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "", "GCC", "linker" };
        if (!artery)
        {
            known.UnionWith(["EIDE", "sdk/startup", "Drivers/CMSIS/Device/Source/gcc"]);
        }
        foreach (var include in includes)
        {
            if (Path.GetFileName(include).Equals("device_support", StringComparison.OrdinalIgnoreCase))

            {
                known.Add(include + "/startup/gcc");
            }
            if (Path.GetFileName(include).Equals("Include", StringComparison.OrdinalIgnoreCase))
            {
                var device = Path.GetDirectoryName(include)!.Replace('\\', '/');
                known.Add(Join(device, "Source/gcc"));
                known.Add(Join(device, "Source/Templates/gcc"));
            }
        }
        return known.Where(folder => folder.Length == 0 || Directory.Exists(PathBoundary.Resolve(root, folder)));
    }

    private static string? FindLinker(string root, string[] folders, Region flash, Region ram, CancellationToken token)
    {
        var matches = new List<string>();
        var count = 0;
        foreach (var folder in folders.SelectMany(path => new[] { path, Join(path, "linker") }).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var absolute = folder.Length == 0 ? root : PathBoundary.Resolve(root, folder);
            if (!Directory.Exists(absolute))
            {
                continue;
            }
            foreach (var file in Directory.EnumerateFiles(absolute, "*.ld"))
            {
                token.ThrowIfCancellationRequested();
                if (++count > 64)
                {
                    throw Unsupported("工程内的 GCC 链接脚本过多，请仅保留当前目标需要的脚本。");
                }
                var relative = Join(folder, Path.GetFileName(file));
                if (VendorBuildInputs.ReadMemory(root, relative) == (flash.Origin, flash.Size, ram.Origin, ram.Size))

                {
                    matches.Add(relative);
                }
            }
        }
        if (count == 0)
        {
            return null;
        }
        if (matches.Count != 1)
        {
            throw Unsupported("请在工程内提供与 MDK IROM 和 IRAM 起址、容量一致的唯一 GCC .ld 链接脚本。");
        }
        return matches[0];
    }

    private static string Join(string directory, string file) => directory.Length == 0 ? file : directory + "/" + file;

    // 厂商工程包含相对于 MDK 子目录的 ../。逐段折叠，拒绝任何越过所选根目录的路径。
    internal static string Resolve(string root, string directory, string path)
    {
        path = path.Trim().Replace('\\', '/');
        if (path.Length == 0 || Path.IsPathRooted(path) || path.Contains('$') || path.Contains('%'))

        {
            throw Unsupported($"仅支持工程内的相对路径，请核对 {path}。");
        }
        var parts = directory.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }
            if (part == "..")
            {
                if (parts.Count == 0)
                {
                    throw Unsupported($"工程路径超出根目录，请先复制依赖并修正相对路径 {path}。");
                }
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            PathBoundary.ValidateFileName(part);
            parts.Add(part);
        }
        if (parts.Count == 0)
        {
            return ".";
        }
        var relative = string.Join('/', parts);
        _ = PathBoundary.Resolve(root, relative);
        return relative;
    }

    internal static async Task<bool> IsGccStartupAsync(string root, string startup, string cpu, CancellationToken token)
    {
        var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, startup), 1024 * 1024, "VENDOR_FILE", token);
        var text = Encoding.UTF8.GetString(bytes);
        var cores = Regex.Matches(text, @"(?im)^[ \t]*\.cpu[ \t]+([a-z0-9-]+)\b");
        if (cores.Count != 1)
        {
            return false;
        }
        var core = cores[0].Groups[1].Value.ToLowerInvariant();
        // F011、L021 的原厂 M0+ 启动文件声明 ARMv6-M 的 cortex-m0 子集。
        var compatible = core == cpu["-mcpu=".Length..] ||
            cpu == "-mcpu=cortex-m0plus" && core == "cortex-m0" &&
            Path.GetFileName(startup).StartsWith("startup_at32", StringComparison.OrdinalIgnoreCase);
        return compatible && Regex.IsMatch(text, @"(?im)^[ \t]*\.syntax[ \t]+unified\b") &&
            Regex.IsMatch(text, @"(?im)^[ \t]*Reset_Handler:");
    }

    internal static string Entry(IEnumerable<string> sources)
    {
        var entries = sources.Where(path => Path.GetFileName(path).Equals("main.c", StringComparison.OrdinalIgnoreCase)).ToArray();
        return entries.Length == 1 ? entries[0] : throw Unsupported("工程中需要唯一参与构建的 main.c。");
    }

    internal static StudioXException Unsupported(string message) => new("VENDOR_LAYOUT", message);
}
