namespace StudioX.Engine;

using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using StudioX.Foundation;

internal sealed record LegacyMdkInputs(string EntryFile, string Startup, string[] Sources, string[] IncludeDirectories,
    string[] Defines, string[] CpuFlags, uint FlashOrigin, uint FlashBytes, uint RamOrigin, uint RamBytes,
    string Standard = "gnu11", string Optimization = "-O0")
{
    internal uint ExtraRamOrigin
    {
        get; init;
    }
    internal uint ExtraRamBytes
    {
        get; init;
    }
    internal LegacyMdkCpu.Region? DeclaredCcm
    {
        get; init;
    }
    internal LegacyMdkLibrary[] Libraries { get; init; } = [];
    internal string[] AssemblyFiles { get; init; } = [];
    internal bool ExportBinary
    {
        get; init;
    }
    internal bool ArmCompiler5
    {
        get; init;
    }
}

/// <summary>只解释选中的 ARM Target。路径以工程文件为基准，但不得离开用户打开的源码根目录。</summary>
internal static class LegacyMdkReader
{
    internal static async Task<LegacyMdkTarget[]> ListAsync(string root, string file, CancellationToken token) =>
        (await LoadAsync(root, file, token)).Select(item => item.Key).ToArray();

    internal static async Task<LegacyMdkInputs> ReadAsync(string root, LegacyMdkTarget target, CancellationToken token)
    {
        var targets = await LoadAsync(root, target.File, token);
        if (!targets.TryGetValue(target, out var selected))

        {
            throw new StudioXException("MDK_TARGET", $"MDK 目标 {target.Name} 或器件 {target.Device} 已变化，请重新打开工程。");
        }
        var options = selected.Element("TargetOption");
        var common = options?.Element("TargetCommonOption");
        var arm = options?.Element("TargetArmAds");
        if (common == null || arm == null || Value(selected, "ToolsetName") is not ("" or "ARM-ADS"))

        {
            throw new StudioXException("MDK_TARGET", $"目标 {target.Name} 缺少 ARM-ADS 配置，不能转换为 ARM GCC 工程。");
        }
        var standard = CheckOptions(common, arm);
        LegacyMdkHardware.CheckVendor(target.Device, Value(common, "Vendor"), Value(common, "PackID"));
        var core = CheckRte(selected.Document!.Root!.Element("RTE"), target.Name);
        var directory = Path.GetDirectoryName(target.File)!.Replace('\\', '/');
        var linker = arm.Element("LDads");
        var scatter = Value(linker, "ScatterFile");
        var cpu = LegacyMdkCpu.Read(Value(common, "Cpu"), arm.Element("ArmAdsMisc"), scatter.Length == 0 ? linker : null,
            allowSramImage: Stm32DownloadCatalog.FindProfile(target.Device) != null);
        if (scatter.Length != 0)

        {
            (cpu.Flash, cpu.Ram) = await LegacyMdkScatter.ReadAsync(root, Resolve(scatter, folder: false), cpu.Flash, cpu.Ram, token);
        }
        var controls = arm.Element("Cads")?.Element("VariousControls");
        var defines = ParseDefines(Value(controls, "Define"));
        var paths = Value(controls, "IncludePath").Split(';', 513, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (paths.Length > 512)
        {
            throw Layout("包含路径超过 512 项。");
        }
        var includes = paths.Select(path => Resolve(path, folder: true)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (core)
        {
            IncludeCmsis(root, includes);
        }
        var sources = new List<string>();
        var libraries = new List<LegacyMdkLibrary>();
        var assembly = new List<string>();
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? startup = null;
        foreach (var group in selected.Elements("Groups").Elements("Group"))
        {
            token.ThrowIfCancellationRequested();
            if (!Included(group.Element("GroupOption"), Value(group, "GroupName")))
            {
                continue;
            }
            foreach (var file in group.Elements("Files").Elements("File"))
            {
                token.ThrowIfCancellationRequested();
                var path = Value(file, "FilePath");
                if (!Included(file.Element("FileOption"), path))
                {
                    continue;
                }
                var type = Value(file, "FileType");
                var extension = Path.GetExtension(path).ToLowerInvariant();
                if (type == "5" || extension is ".h" or ".hpp" or ".inc" or ".inl" or ".txt" or ".md" or ".svd")
                {
                    continue;
                }
                if (extension == ".c" && type is "" or "1" ||
                    extension is ".cpp" or ".cc" or ".cxx" && type is "" or "8")
                {
                    var source = Resolve(path, folder: false);
                    if (!unique.Add(source))
                    {
                        throw Layout($"所选目标重复编译 {source}，请检查分组与排除设置。");
                    }
                    if (sources.Count == 4096)
                    {
                        throw Layout("编译单元超过 4096 个。");
                    }
                    sources.Add(source);
                }
                else if (extension is ".s" or ".asm" && type is "" or "2" &&
                    Path.GetFileName(path.Replace('\\', '/')).StartsWith("startup", StringComparison.OrdinalIgnoreCase))
                {
                    if (startup != null)
                    {
                        throw Layout($"同时启用了 {startup} 和 {path}，请只保留一个启动文件。");
                    }
                    startup = Resolve(path, folder: false);
                }
                else if (extension is ".lib" or ".a" && type is "" or "4")
                {
                    var library = Resolve(path, folder: false);
                    if (libraries.Count >= 32 || !unique.Add(library))
                    {
                        throw Layout($"静态库重复或超过 32 个：{library}。");
                    }
                    libraries.Add(await LegacyMdkLibrary.ValidateAsync(root, library, cpu.Flags, token));
                }
                else if (extension is ".asm" or ".s" && type is "" or "2")
                {
                    var source = Resolve(path, folder: false);
                    if (assembly.Count >= 32 || !unique.Add(source))
                    {
                        throw Layout($"汇编单元重复或超过 32 个：{source}。");
                    }
                    assembly.Add(source);
                }
                else
                {
                    throw Layout($"无法安全迁移 {path}（MDK 文件类型 {type}）。请核对附加汇编、二进制库或非 C/C++ 源文件。");
                }
            }
        }
        if (startup == null)
        {
            throw Layout("所选目标缺少启用的 startup*.s 或 startup*.asm 启动文件。");
        }
        var entries = sources.Where(s => Path.GetFileNameWithoutExtension(s).Equals("main", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries.Length != 1)
        {
            throw Layout("所选目标应包含唯一参与编译的 main.c 或 main.cpp 入口。");
        }
        AddDeviceDefine(target.Device, Value(common, "PackID"), startup, defines);
        if (includes.Count > 512 || defines.Count > 512)
        {
            throw Layout("包含路径或预处理宏超过 512 项。");
        }
        return new(entries[0], startup, [.. sources], [.. includes], [.. defines], cpu.Flags,
            cpu.Flash.Origin, cpu.Flash.Bytes, cpu.Ram.Origin, cpu.Ram.Bytes, standard)
        {
            ExtraRamOrigin = cpu.ExtraRam.Origin,
            ExtraRamBytes = cpu.ExtraRam.Bytes,
            // IRAM2 不参与自动分配时，仍可依据器件声明核对显式指定地址的 CCM 静态池。
            DeclaredCcm = Stm32DownloadCatalog.FindProfile(target.Device)?.Id[..9] is "STM32F405" or "STM32F407" or "STM32F415" or "STM32F417" &&
                LegacyMdkCpu.CpuRegion(Value(common, "Cpu"), "IRAM2") is { Origin: 0x10000000, Bytes: <= 65536 } ccm ? ccm : null,
            Libraries = [.. libraries],
            AssemblyFiles = [.. assembly],
            ArmCompiler5 = Value(selected, "uAC6") == "0",
            ExportBinary = common.Element("AfterMake")?.Elements().Any(ActiveEvent) == true
        };

        string Resolve(string value, bool folder)
        {
            token.ThrowIfCancellationRequested();
            var path = value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
            var relative = VendorMdkProject.Resolve(root, directory, path);
            if (folder && relative == ".")
            {
                return ".";
            }
            if (relative == "." || relative.Any(c => char.IsControl(c) || "$;[]\"%&|<>^!#".Contains(c)) ||
                relative.Split('/')[0].ToLowerInvariant() is ".build" or ".studiox" or ".git")

            {
                throw Layout($"不支持此 MDK 输入路径 {value}。");
            }
            var full = PathBoundary.Resolve(root, relative);
            // Keil 模板常保留未启用的示例目录。保持 -I 顺序，GCC 会在缺少实际引用的头文件时报错。
            // 源文件和启动文件仍须存在，也不能把普通文件当作搜索目录。
            if (folder ? File.Exists(full) : !File.Exists(full))

            {
                throw new StudioXException("MDK_INPUT", $"目标 {target.Name} 缺少 {relative}，请核对工程根目录及依赖。");
            }
            return relative;
        }
    }

    private static async Task<Dictionary<LegacyMdkTarget, XElement>> LoadAsync(string root, string file, CancellationToken token)
    {
        if (Path.GetExtension(file).ToLowerInvariant() is not (".uvprojx" or ".uvproj"))

        {
            throw new StudioXException("MDK_FILE", "请选择 ARM .uvprojx 或 .uvproj 文件。");
        }
        const int limit = 8 * 1024 * 1024;
        var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, file), limit, "MDK_FILE", token);
        XDocument document;
        try
        {
            // 旧 MDK 可显式声明 GB2312 / GBK。仅为本次读取指定严格解码器，不改变宿主默认代码页。
            var header = Encoding.ASCII.GetString(bytes, 0, Math.Min(256, bytes.Length));
            var encoding = Regex.Match(header, """\A<\?xml\s+[^?>]*\bencoding\s*=\s*['"](gb2312|gbk|gb18030|cp936)['"]""",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Groups[1].Value;
            using var stream = new MemoryStream(bytes, writable: false);
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = limit };
            using var reader = encoding.Length == 0 ? XmlReader.Create(stream, settings) :
                XmlReader.Create(new StringReader(CodePagesEncodingProvider.Instance.GetEncoding(
                    encoding.Equals("gb18030", StringComparison.OrdinalIgnoreCase) ? 54936 : 936,
                    EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!.GetString(bytes)), settings);
            document = XDocument.Load(reader);
        }
        catch (Exception ex) when (ex is XmlException or DecoderFallbackException)
        {
            throw new StudioXException("MDK_FILE", $"无法解析 MDK 工程 {file}。{ex.Message}", ex);
        }
        var project = document.Root;
        if (project?.Name != "Project" || project.Elements("Targets").Count() != 1)

        {
            throw Layout($"{file} 缺少唯一的 Project/Targets。");
        }
        var targets = new Dictionary<LegacyMdkTarget, XElement>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = project.Element("Targets")!.Elements("Target");
        if (!entries.Any())
        {
            throw new StudioXException("MDK_TARGET", $"{file} 中没有 Target。");
        }
        foreach (var selected in entries)
        {
            token.ThrowIfCancellationRequested();
            // 同一目录甚至同一工程可能有不同架构的 Target。非 ARM 目标不参与选择和重名检查。
            var options = selected.Element("TargetOption");
            if (options?.Element("Target51") != null || options?.Element("Target251") != null ||
                Value(selected, "ToolsetName") is not ("" or "ARM-ADS"))
            {
                continue;
            }
            if (selected.Elements("TargetName").Count() != 1 || selected.Elements("TargetOption").Count() != 1 ||
                selected.Element("TargetOption")!.Elements("TargetCommonOption").Count() != 1)

            {
                throw new StudioXException("MDK_TARGET", $"{file} 缺少唯一的 TargetName 或 TargetCommonOption。");
            }
            var name = Value(selected, "TargetName");
            var common = selected.Element("TargetOption")!.Element("TargetCommonOption")!;
            var part = Value(common, "Device");
            if (Value(common, "Vendor") == "ArteryTek" && part.StartsWith("-AT32", StringComparison.Ordinal))
            {
                part = part[1..];
            }
            if (name.Length is 0 or > 256 || name.Any(char.IsControl) || !names.Add(name) || names.Count > 64 ||
                common.Elements("Device").Count() != 1 || part.Length is 0 or > 96 ||
                part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))

            {
                throw new StudioXException("MDK_TARGET", $"{file} 的 Target 名称或器件不完整、名称重复或数量超过 64。");
            }
            targets.Add(new(file, name, part), selected);
        }
        return targets;
    }

    private static bool ActiveEvent(XElement element) =>
        element.Name.LocalName.StartsWith("RunUserProg", StringComparison.Ordinal) && element.Value.Trim() != "0";

    // 只识别当前 Target 的 AXF → BIN 数据转换。永远不调用命令，也不写 Keil 的输出目录。
    private static bool BinaryExport(XElement common, XElement run)
    {
        if (run.Value.Trim() != "1" || run.Parent != common.Element("AfterMake") ||
            run.Name.LocalName is not ("RunUserProg1" or "RunUserProg2"))
        {
            return false;
        }
        var name = Value(common, "OutputName");
        var dir = Value(common, "OutputDirectory").Replace('\\', '/');
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_.-]+\z") || !Regex.IsMatch(dir, @"\A(?:[A-Za-z0-9_.-]+/)*\z"))
        {
            return false;
        }
        var command = Value(run.Parent, "UserProg" + run.Name.LocalName[^1] + "Name").Replace('\\', '/');
        return string.Join(' ', command.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            .Equals($"fromelf.exe --bin -o {dir}{name}.bin {dir}{name}.axf", StringComparison.OrdinalIgnoreCase);
    }

    private static string CheckOptions(XElement common, XElement arm)
    {
        // TargetOption 下的编译、汇编和存储区配置应为单值，不能只取第一个而忽略另一套输入。
        if (arm.Parent!.Elements("TargetArmAds").Count() != 1 ||
            arm.DescendantsAndSelf().Concat(common.DescendantsAndSelf()).Any(x => x.Elements().GroupBy(y => y.Name).Any(g => g.Count() > 1)))

        {
            throw Options("MDK 目标包含重复的配置字段，无法确定有效的编译和存储区选项。");
        }
        if (common.Descendants().Any(x => ActiveEvent(x) && !BinaryExport(common, x)))

        {
            throw Options("目标启用了外部构建事件，StudioX 不执行 Keil 脚本。请先处理依赖并禁用事件。");
        }
        if (Value(common, "CreateLib") == "1" || Value(common, "CreateExecutable") == "0")

        {
            throw Options("请选择生成可执行固件的 Target，不能将库目标转换为固件。");
        }
        if (Value(common, "UseEnv") == "1" || HasText(common, "IncludePath", "LibPath", "Asm", "Cmp", "Linker", "BinPath"))

        {
            throw Options("配置依赖 Keil 全局工具或环境路径，请先将依赖整理到工程内。");
        }
        var link = arm.Element("LDads");
        var scatter = Value(link, "ScatterFile");
        if (HasText(link, "LinkerInputFile", "IncludeLibs", "IncludeLibsPath", "pXoBase") ||
            (scatter.Length == 0 ? Value(link, "useFile") == "1" || Value(link, "useTarget") == "0" :
                Value(link, "umfTarg") != "0" || Value(link, "useTarget") == "1" ||
                !scatter.EndsWith(".sct", StringComparison.OrdinalIgnoreCase)))

        {
            throw Options("目标使用自定义 Scatter、链接输入或内存布局，请先核对等价的 GCC 配置。");
        }
        var controls = arm.Element("Cads")?.Element("VariousControls");
        var assembly = arm.Element("Aads")?.Element("VariousControls");
        if (HasText(controls, "Undefine") || HasText(assembly, "Define", "Undefine", "IncludePath", "MiscControls") ||
            arm.Descendants().Any(e => e.Name.LocalName is "Ropi" or "Rwpi" or "noStLib" or "useXO" && e.Value.Trim() == "1"))

        {
            throw Options("目标含无法映射的取消宏、汇编设置或专用代码生成选项。");
        }
        // 原厂例程常见的 --diag_suppress 仅影响 ARMCC 诊断。不能把其余选项原样传给 GCC。
        var standard = Value(arm.Element("Cads"), "uC99") == "1" ? "gnu99" : "gnu11";
        foreach (var (flags, isCompiler) in new[] { (Value(controls, "MiscControls"), true), (Value(link, "Misc"), false) })
        {
            foreach (var flag in flags.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (Regex.IsMatch(flag, @"\A--diag_suppress=[A-Za-z0-9_,]+\z"))
                {
                    continue;
                }
                // 旧 ARMCC 的诊断语言和多字节字符选项不传给 GCC，源码按原始字节交给工具链。
                if (isCompiler && flag is "--locale=english" or "--no-multibyte-chars")
                {
                    continue;
                }
                if (isCompiler && flag.Equals("--c99", StringComparison.OrdinalIgnoreCase))
                {
                    standard = "gnu99";
                }
                else
                {
                    throw Options($"无法将 MDK 选项 {flag} 安全转换为 GCC 选项。");
                }
            }
        }
        return standard;
    }

    private static bool Included(XElement? options, string label)
    {
        if (options == null)
        {
            return true;
        }
        var common = options.Element("CommonProperty");
        var include = Value(common, "IncludeInBuild");
        if (include == "0")
        {
            return false;
        }
        if (include is not ("" or "1" or "2") || HasText(common, "CustomArgument", "IncludeLibraryModules") ||
            Value(common, "UseCPPCompiler") == "1" || options.Elements().Any(e => e.Name.LocalName != "CommonProperty"))

        {
            throw Options($"组或文件 {label} 含独立的构建选项，请先统一为目标级配置。");
        }
        return true;
    }

    private static bool CheckRte(XElement? rte, string target)
    {
        bool Applies(XElement element)
        {
            var names = element.Element("targetInfos")?.Elements("targetInfo").ToArray() ?? [];
            return names.Length == 0 || names.Any(t => (string?)t.Attribute("name") == target);
        }
        var components = rte?.Element("components")?.Elements().Where(Applies).ToArray() ?? [];
        if (rte?.Element("files")?.Elements().Any(Applies) == true ||
            components.Any(e => (string?)e.Attribute("Cclass") != "CMSIS" || (string?)e.Attribute("Cgroup") != "CORE"))

        {
            throw Options("目标使用外部 RTE 文件或中间件，请将依赖显式加入工程并移除 RTE 依赖。");
        }
        return components.Length != 0;
    }

    private static void IncludeCmsis(string root, List<string> includes)
    {
        // CMSIS CORE 在 MDK 中可能由 Pack 隐式提供。仅补工程内经确认的标准头文件目录。
        bool HasCore(string path)
        {
            var prefix = path == "." ? "" : path + "/";
            return File.Exists(PathBoundary.Resolve(root, prefix + "core_cmInstr.h")) ||
                File.Exists(PathBoundary.Resolve(root, prefix + "cmsis_compiler.h"));
        }
        if (includes.Any(HasCore))
        {
            return;
        }
        foreach (var folder in new[] { "Drivers/CMSIS/Include", "Drivers/CMSIS/Core/Include", "Libraries/CMSIS/Include" })
        {
            if (!HasCore(folder))
            {
                continue;
            }
            includes.Add(folder);
            return;
        }
    }

    private static List<string> ParseDefines(string text)
    {
        var result = new List<string>();
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        var parts = text.Split([',', ';', ' ', '\t', '\r', '\n'], 513, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 512)
        {
            throw Layout("预处理宏超过 512 项。");
        }
        foreach (var define in parts)
        {
            if (define.Length > 512 || !Regex.IsMatch(define, @"\A[A-Za-z_][A-Za-z_0-9]*(?:=[A-Za-z0-9_+./():*-]+)?\z"))

            {
                throw Options($"预处理宏 {define} 包含复杂表达式或无法转换的字符。");
            }
            var name = define.Split('=', 2)[0];
            if (seen.TryAdd(name, define))
            {
                result.Add(define);
            }
            else if (seen[name] != define)
            {
                throw Options($"预处理宏 {name} 定义冲突。");
            }
        }
        return result;
    }

    private static void AddDeviceDefine(string device, string pack, string startup, List<string> defines)
    {
        // HAL 的 STM32F4xx 是家族选择，不能替代 DFP 隐式提供的精确 CMSIS 宏。
        if (pack.StartsWith("Keil.STM32F4xx_DFP.", StringComparison.OrdinalIgnoreCase) &&
            defines.Contains("USE_HAL_DRIVER") && Stm32DownloadCatalog.FindProfile(device) is { } profile &&
            profile.Id.StartsWith("STM32F4", StringComparison.Ordinal) &&
            Path.GetFileNameWithoutExtension(startup).Equals("startup_" + profile.CmsisDefine, StringComparison.OrdinalIgnoreCase))
        {
            if (!defines.Any(d => d.Split('=', 2)[0] == profile.CmsisDefine))
            {
                defines.Add(profile.CmsisDefine);
            }
            return;
        }
        // Keil.STM32F1xx_DFP 2.4.1 的 compile/define 由 Pack 隐式注入。还须核对所选 SPL 启动向量。
        if (!pack.StartsWith("Keil.STM32F1xx_DFP.", StringComparison.OrdinalIgnoreCase) ||
            !defines.Any(d => d.Split('=', 2)[0] == "USE_STDPERIPH_DRIVER"))
        {
            return;
        }
        var symbol = Stm32SplSymbol(device);
        if (symbol == null)
        {
            return;
        }
        if (!Path.GetFileNameWithoutExtension(startup).Equals("startup_" + symbol, StringComparison.OrdinalIgnoreCase) ||
            defines.Any(d => Regex.IsMatch(d, @"\ASTM32F10X_(?:[LMH]D(?:_VL)?|XL|CL)(?:=|\z)") && d.Split('=', 2)[0] != symbol))

        {
            throw Options($"器件 {device} 与所选 SPL 向量或密度宏不一致，应为 {symbol}。");
        }
        if (!defines.Any(d => d.Split('=', 2)[0] == symbol))
        {
            defines.Add(symbol);
        }
    }

    internal static string? Stm32SplSymbol(string device)
    {
        var name = Stm32DownloadCatalog.FindProfile(device)?.Id ?? device.ToUpperInvariant();
        if (name.Length != 11 || !name.StartsWith("STM32F10", StringComparison.Ordinal))
        {
            return null;
        }
        var suffix = (name[8], name[9], name[10]) switch
        {
            ('5', 'R' or 'V', '8' or 'B' or 'C') or ('7', 'R' or 'V', 'B' or 'C') => "CL",
            ('0', 'C' or 'R', '4' or '6') => "LD_VL",
            ('0', 'C' or 'R' or 'V', '8' or 'B') => "MD_VL",
            ('0', 'R' or 'V' or 'Z', 'C' or 'D' or 'E') => "HD_VL",
            ('1' or '3', 'C' or 'R' or 'T', '4' or '6') or ('2', 'C' or 'R', '4' or '6') => "LD",
            ('1' or '3', 'C' or 'R' or 'T' or 'V', '8' or 'B') or ('2', 'C' or 'R', '8' or 'B') => "MD",
            ('1' or '3', 'R' or 'V' or 'Z', 'C' or 'D' or 'E') => "HD",
            ('1' or '3', 'R' or 'V' or 'Z', 'F' or 'G') => "XL",
            _ => null
        };
        return suffix == null ? null : "STM32F10X_" + suffix;
    }

    private static string Value(XElement? source, string name) => source?.Element(name)?.Value.Trim() ?? "";
    private static bool HasText(XElement? source, params string[] names) => names.Any(name => Value(source, name).Length > 0);
    private static StudioXException Layout(string message) => new("MDK_LAYOUT", message);
    private static StudioXException Options(string message) => new("MDK_OPTIONS", message);
}
