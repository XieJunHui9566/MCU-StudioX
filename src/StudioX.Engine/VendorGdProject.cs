namespace StudioX.Engine;

using System.Xml.Linq;
using StudioX.Foundation;

/// <summary>从 GD32 Embedded Builder 导出的 CDT Debug 目标读取声明。绝不执行项目里的工具或 Makefile。</summary>
internal static class VendorGdProject
{
    private const string Arm = "com.gigadevice.mbs.arm.";
    private const string Option = Arm + "option.";
    private const string Settings = "com.gigadevice.mbs.option.toolSettings.";

    internal static async Task<VendorBuildPlan> ReadAsync(string root, VendorProjectInspection inspection, CancellationToken token)
    {
        const string project = ".cproject";
        var path = PathBoundary.Resolve(root, project);
        if (!File.Exists(path))
        {
            throw Incomplete(project);
        }
        if (inspection.MissingSourceDirectories.Count != 0)

        {
            throw Incomplete(string.Join("、", inspection.MissingSourceDirectories));
        }
        var target = VendorGdTarget.Find(inspection.DeclaredDevice)
            ?? throw new StudioXException("VENDOR_DEVICE", $"当前无法核对 {inspection.DeclaredDevice} 的 GD32 启动文件与内存布局。");

        var bytes = await BoundedFile.ReadAllBytesAsync(path, 8 * 1024 * 1024, "VENDOR_FILE", token);
        var xml = VendorProjectInspector.ParseXml(bytes, project);
        var debug = One(xml.Elements("cproject").Elements("storageModule").Elements("cconfiguration")
            .Elements("storageModule").Elements("configuration")
            .Where(item => (string?)item.Attribute("parent") == Arm + "configuration.debug"), "GD ARM MCU Debug");
        if (debug.Elements("fileInfo").Any() || !string.IsNullOrWhiteSpace((string?)debug.Attribute("prebuildStep")) ||
            !string.IsNullOrWhiteSpace((string?)debug.Attribute("postbuildStep")))

        {
            throw Unsupported("逐文件编译选项或构建前后步骤");
        }
        var folder = One(debug.Elements("folderInfo"), "工程级编译配置");
        var chain = One(folder.Elements("toolChain"), "工具链");
        if ((string?)chain.Attribute("superClass") != Arm + "toolChain.elf.debug" ||
            !string.IsNullOrEmpty((string?)folder.Attribute("resourcePath")))

        {
            throw Unsupported("GD ARM MCU Debug 工具链或目录级选项");
        }
        var options = ReadOptions(chain);
        string? Value(string key) => (string?)options.GetValueOrDefault(key)?.Attribute("value");
        string[] Values(string key) => options.GetValueOrDefault(key)?.Elements("listOptionValue")
            .Select(item => ((string?)item.Attribute("value") ?? "").Trim())
            .Where(value => value.Length != 0).Distinct(StringComparer.Ordinal).ToArray() ?? [];

        if (!string.Equals(Value("targetMcu.partNo"), inspection.DeclaredDevice, StringComparison.OrdinalIgnoreCase))

        {
            throw new StudioXException("VENDOR_CONFLICT", "GD32 Debug 目标与 .gdc 中的完整料号不一致。");
        }
        var cpu = ProcessorFlags(target, Value);
        var defines = Values("CCompiler.symbols.defs");
        var asm = Values("assembler.symbols.defs");
        if (asm.Length != 0 && !asm.ToHashSet(StringComparer.Ordinal).SetEquals(defines))

        {
            throw Unsupported("汇编与 C 使用不同的宏");
        }
        var symbols = defines.Select(d => d.Split('=', 2)[0]).ToHashSet(StringComparer.Ordinal);
        if (symbols.Count != defines.Length || !target.Symbols.All(defines.Contains) ||
            symbols.Any(s => s.StartsWith("GD32", StringComparison.Ordinal) && !target.Symbols.Contains(s) &&
                !(target.Series == "GD32G5x3" && s == "GD32G5X3")))

        {
            throw Unsupported($"器件宏，应包含 {string.Join("、", target.Symbols)} 且不能有冲突定义");
        }

        var standard = Value("CCompiler.general.std") switch
        {
            null or Settings + "CCompiler.std.gnu11" => "gnu11",
            Settings + "CCompiler.std.c99" => "c99",
            _ => throw Unsupported("C 语言标准")
        };
        var optimization = Value("optimization.allOptions") switch
        {
            "-O0 -fmessage-length=0 -fsigned-char -ffunction-sections -fdata-sections" => "-O0",
            "-Os -fmessage-length=0 -fsigned-char -ffunction-sections -fdata-sections" => "-Os",
            _ => throw Unsupported("优化选项")
        };
        if (Value("optimization.level") is { } level &&
            level != Settings + "optimization.level." + (optimization == "-O0" ? "none" : "size"))

        {
            throw Unsupported("优化级别冲突");
        }

        var includes = Values("CCompiler.includes.paths").Select(ProjectDirectory).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (includes.Length == 0)
        {
            throw Incomplete("Debug 头文件路径");
        }
        if (Values("linker.libraries.paths") is not [var library] || Values("linker.general.scriptFile") is not [var script])

        {
            throw Unsupported("需要唯一的 GCC 链接目录和链接脚本");
        }
        script = Unquote(script);
        PathBoundary.ValidateFileName(script);
        if (!script.EndsWith(".ld", StringComparison.OrdinalIgnoreCase))
        {
            throw Unsupported("GCC 链接脚本");
        }
        var linker = ProjectDirectory(library) + "/" + script;
        if (!File.Exists(PathBoundary.Resolve(root, linker)))
        {
            throw Incomplete(linker);
        }
        var tcm = target.Tcm;
        var mainRamKiB = tcm?.MainKiB ?? target.RamKiB;
        var memory = VendorBuildInputs.ReadMemory(root, linker, tcm, out var privateLinker);
        if (memory.FlashOrigin != 0x08000000 || memory.FlashBytes != target.FlashKiB * 1024 ||
            memory.RamOrigin != 0x20000000 || !target.MatchesRam(memory.RamBytes))

        {
            throw new StudioXException("VENDOR_MEMORY", $"{linker} 的内存布局与 {inspection.DeclaredDevice} 不一致。" +
                            $"预期 Flash 0x08000000 / {target.FlashKiB} KiB，主 RAM 0x20000000 / {mainRamKiB} KiB。");
        }

        var sources = Sources(root, debug, token);
        if (!sources.Contains("src/main.c", StringComparer.Ordinal))
        {
            throw Incomplete("src/main.c");
        }
        var startup = "gcc_startup/" + target.Startup;
        if (!sources.Where(s => Path.GetFileName(s).StartsWith("startup_", StringComparison.OrdinalIgnoreCase) &&
            Path.GetExtension(s) is ".s" or ".S").SequenceEqual([startup], StringComparer.Ordinal))

        {
            throw Incomplete($"唯一且匹配器件的 {startup}");
        }
        return new("src/main.c", linker, sources, includes, defines, cpu, memory.FlashOrigin, memory.FlashBytes,
            memory.RamOrigin, memory.RamBytes, standard, optimization)
        {
            TcmLayout = tcm,
            PrivateLinkerScript = privateLinker
        };
    }

    private static string[] ProcessorFlags(VendorGdTarget target, Func<string, string?> value)
    {
        // 以明确的器件表和可核对的选项重建参数，拒绝直接转发 allOptions 字符串。
        var family = value("targetProcessor.ARMFamily");
        if (family != target.Core && family != Option + "targetProcessor.ARMFamily." + target.Core)

        {
            throw Unsupported("处理器内核不符合器件记录");
        }
        string[] cpu = ["-mcpu=" + target.Core, "-mthumb"];
        var abi = value("targetProcessor.fpu.abi");
        var unit = value("targetProcessor.fpu.unit");
        if (abi == Option + "targetProcessor.fpu.abi.hard" && target.Fpu is { } fpu)
        {
            // F527 的旧版官方例程使用 FPv4 单精度子集，新导出配置为 FPv5 单精度。
            if (target.Series == "GD32F527" && unit == Option + "targetProcessor.fpu.unit.fpv4spd16")

            {
                fpu = "fpv4-sp-d16";
            }
            if (unit != Option + "targetProcessor.fpu.unit." + fpu.Replace("-", ""))

            {
                throw Unsupported("FPU 型号");
            }
            cpu = [.. cpu, "-mfloat-abi=hard", "-mfpu=" + fpu];
        }
        else if (abi is not (null or Option + "targetProcessor.fpu.abi.default") || unit is not null)

        {
            throw Unsupported("浮点 ABI");
        }
        if (value("targetProcessor.allOptions")?.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .SequenceEqual(cpu, StringComparer.Ordinal) != true)

        {
            throw Unsupported("CPU 选项与内核、浮点配置不一致");
        }
        return cpu;
    }

    private static Dictionary<string, XElement> ReadOptions(XElement chain)
    {
        var options = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var option in chain.Elements("option").Concat(chain.Elements("tool").Elements("option")))
        {
            var id = (string?)option.Attribute("superClass") ?? "";
            if (!id.StartsWith(Option, StringComparison.Ordinal))
            {
                throw Unsupported(id);
            }
            var key = id[Option.Length..];
            if (!options.TryAdd(key, option))
            {
                throw Unsupported("重复的 " + key);
            }
            var value = ((string?)option.Attribute("value"))?.Trim();
            // 只处理已映射字段。厂商相对工具路径和诊断展示选项不参与执行，保留链接器原始 RWX 诊断。
            var known = key switch
            {
                "CCompiler.includes.paths" or "CCompiler.symbols.defs" or "CCompiler.general.std" or
                "assembler.symbols.defs" or "linker.libraries.paths" or "linker.general.scriptFile" or
                "targetMcu.partNo" or "targetProcessor.allOptions" or "targetProcessor.ARMFamily" or
                "targetProcessor.fpu.abi" or "targetProcessor.fpu.unit" or "optimization.level" or
                "optimization.allOptions" or "optimization.messageLength" => true,
                "optimization.signedChar" or "optimization.functionSections" or "optimization.dataSections" or
                "assembler.preprocessor.usepreprocessor" or "linker.general.gcsections" or "cpp.linker.general.gcsections"
                    => value is null or "true",
                "optimization.noCommon" or "linker.misc.cref" => value is null or "false",
                "debugging.level" => value == Settings + "debugging.level.max",
                "debugging.allOptions" => value == "-g3",
                "linker.misc.other" => value is "" or "-Wl,--no-warn-rwx-segments",
                "project.type" or "targetProcessor.other" => string.IsNullOrEmpty(value),
                _ => key.StartsWith("toolChain.", StringComparison.Ordinal) || key.StartsWith("warnings.", StringComparison.Ordinal)
            };
            if (!known)
            {
                throw Unsupported(key);
            }
        }
        return options;
    }

    private static string[] Sources(string root, XElement debug, CancellationToken token)
    {
        var files = new List<string>();
        var scanned = 0;
        foreach (var entry in One(debug.Elements("sourceEntries"), "源码目录").Elements("entry"))
        {
            if ((string?)entry.Attribute("kind") != "sourcePath")
            {
                throw Unsupported("源码目录类型");
            }
            var path = ((string?)entry.Attribute("name") ?? "").Replace('\\', '/');
            if (path is ".settings" or ".vscode" or "GD ARM MCU Debug" or "GD ARM MCU Release" or "openocd_gdlink")

            {
                continue;
            }
            var excluded = ((string?)entry.Attribute("excluding") ?? "").Replace('\\', '/')
                .Split('|', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => path + "/" + part.TrimEnd('/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in excluded)
            {
                _ = LocalDirectory(root, item);
            }
            Visit(path, excluded, 0);
        }
        // CDT 的 managed builder 按相反的文件顺序写入 objects.list。保持顺序以免改变中断入口与段布局。
        return files.OrderDescending(StringComparer.Ordinal).ToArray();

        void Visit(string directory, HashSet<string> excluded, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 48)
            {
                throw Unsupported("源码目录嵌套过深");
            }
            var local = LocalDirectory(root, directory);
            if (!Directory.Exists(local))
            {
                throw Incomplete(directory);
            }
            foreach (var file in Directory.EnumerateFileSystemEntries(local))
            {
                token.ThrowIfCancellationRequested();
                if (++scanned > 32768)
                {
                    throw Unsupported("源码目录包含过多文件");
                }
                var relative = directory + "/" + Path.GetFileName(file);
                if (excluded.Contains(relative))
                {
                    continue;
                }
                var resolved = PathBoundary.Resolve(root, relative);
                if (Directory.Exists(resolved))
                {
                    Visit(relative, excluded, depth + 1);
                }
                else if (Path.GetExtension(relative) is ".c" or ".S" or ".s")
                {
                    files.Add(relative);
                }
                else if (Path.GetExtension(relative).ToLowerInvariant() is ".cc" or ".cxx" or ".cpp" or ".c")

                {
                    throw Unsupported($"当前仅支持 C 和 GCC 汇编，发现 {relative}");
                }
            }
        }
    }

    private static string LocalDirectory(string root, string path)
    {
        if (path.Length > 0 && path[0] is '.' or '@' or '-' || path.Contains('$'))

        {
            throw Unsupported("工程外部目录或动态路径");
        }
        return PathBoundary.Resolve(root, path);
    }

    private static string ProjectDirectory(string value)
    {
        // 相对目录的起点是 GD ARM MCU Debug。仅去掉一层 ../，其余层级由统一路径边界验证。
        var path = Unquote(value).Replace('\\', '/');
        return path.StartsWith("../", StringComparison.Ordinal) && path.Length > 3
            ? path[3..] : throw Unsupported("仅支持工程内的相对路径 " + value);
    }

    private static string Unquote(string path) =>
        path.Length >= 2 && path[0] == '"' && path[^1] == '"' ? path[1..^1] : path;

    private static XElement One(IEnumerable<XElement> matches, string name) => matches.Take(2).ToArray() is [var item]
        ? item : throw Unsupported("缺少或存在多个" + name);

    private static StudioXException Unsupported(string detail) =>
        new("VENDOR_OPTIONS", "无法安全映射 GD32 工程的 Debug 配置，请核对 " + detail + "。");

    private static StudioXException Incomplete(string detail) =>
        new("VENDOR_INPUT", $"GD32 工程缺少 {detail}。请在 GD32 Embedded Builder 中打开 .gdc 并使用 Project → Generate Code 生成完整工程。");
}
