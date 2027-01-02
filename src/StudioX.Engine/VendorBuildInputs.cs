namespace StudioX.Engine;

using System.Globalization;
using System.Text.RegularExpressions;
using StudioX.Foundation;

internal static class VendorBuildInputs
{
    // 只接受常量内存表。链接脚本可能包含表达式、INCLUDE 或多个存储区，不能据此猜测容量。
    internal static (uint FlashOrigin, uint FlashBytes, uint RamOrigin, uint RamBytes) ReadMemory(string root, string linkerScript) =>
        ReadMemory(root, linkerScript, null, out _);

    internal static (uint FlashOrigin, uint FlashBytes, uint RamOrigin, uint RamBytes) ReadMemory(
        string root, string linkerScript, VendorTcmLayout? layout, out string? privateLinker)
    {
        privateLinker = null;
        using var stream = File.OpenRead(PathBoundary.Resolve(root, linkerScript));
        if (stream.Length > 1024 * 1024)
        {
            throw Invalid();
        }
        using var reader = new StreamReader(stream);
        var source = reader.ReadToEnd();
        // 保留原始位置，以便仅在私有副本中替换 RAM 长度，不改动注释或其余段。
        var script = Regex.Replace(source, @"/\*.*?\*/", m => layout == null ? " " : new string(' ', m.Length),
            RegexOptions.Singleline, TimeSpan.FromSeconds(1));
        // 仅允许工具集自己的标准库。拒绝额外的脚本、输入路径或重定向链接输出。
        var core = Regex.Replace(script, @"\bGROUP\s*\((?:\s*lib(?:gcc|c|m|nosys)\.a)+\s*\)", "", RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
        if (Regex.IsMatch(core, @"\b(?:INCLUDE|INPUT|GROUP|SEARCH_DIR|OUTPUT|STARTUP|AS_NEEDED)\b", RegexOptions.IgnoreCase))

        {
            throw new StudioXException("VENDOR_LINKER", "链接脚本引用了其他脚本、外部文件或自定义输出，请使用独立的厂商 GCC 链接脚本。");
        }
        var blocks = Regex.Matches(script, @"\bMEMORY\s*\{([^{}]*)\}", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (blocks.Count != 1)
        {
            throw Invalid();
        }
        var lines = blocks[0].Groups[1].Value;
        var flash = Region("FLASH|ROM");
        var ram = Region("RAM|SRAM");
        if (layout == null)
        {
            return (flash.Start, flash.Size, ram.Start, ram.Size);
        }

        // GD32EB 旧脚本的 RAM 长度已计入 TCM，同时又单列 TCMRAM。仅修正这一确定的重复计数。
        // 已按主 SRAM 声明的工程原样交给链接器。自定义分区不按整块内存推算。
        var mainBytes = layout.MainKiB * 1024;
        var remaining = lines.ToCharArray();
        void Consume(Match match) => remaining.AsSpan(match.Index, match.Length).Fill(' ');
        Consume(flash.Match);
        Consume(ram.Match);
        var tcm = Regex.IsMatch(lines, @"\b" + layout.Region + @"\b", RegexOptions.IgnoreCase);
        if (tcm)
        {
            var aux = Region(layout.Region);
            if ((aux.Start, aux.Size) != (layout.TcmOrigin, layout.TcmKiB * 1024))
            {
                throw SplitMemory();
            }
            Consume(aux.Match);
        }
        if (remaining.Any(c => !char.IsWhiteSpace(c)) || ram.Start != 0x20000000)
        {
            throw SplitMemory();
        }
        if (!tcm && layout.ContiguousAlias && ram.Size == mainBytes + layout.TcmKiB * 1024)

        {
            return (flash.Start, flash.Size, ram.Start, ram.Size);
        }
        if (ram.Size != mainBytes)
        {
            if (!tcm || ram.Size != mainBytes + layout.TcmKiB * 1024)
            {
                throw SplitMemory();
            }
            var length = ram.Match.Groups[2];
            var start = blocks[0].Groups[1].Index + length.Index;
            var value = ram.Match.Groups[3].Value.ToUpperInvariant() switch
            {
                "" => mainBytes,
                "K" => layout.MainKiB,
                "M" when layout.MainKiB % 1024 == 0 => layout.MainKiB / 1024,
                _ => throw SplitMemory()
            };
            privateLinker = source[..start] + value.ToString(CultureInfo.InvariantCulture) + source[(start + length.Length)..];
        }
        return (flash.Start, flash.Size, ram.Start, mainBytes);

        StudioXException SplitMemory() => new("VENDOR_MEMORY", $"{linkerScript} 的内存分区无法确认。" +
            $"主 RAM 应为 0x20000000 / {layout.MainKiB} KiB，单列的 {layout.Region} 为 0x{layout.TcmOrigin:X8} / {layout.TcmKiB} KiB。");

        (uint Start, uint Size, Match Match) Region(string names)
        {
            const string number = @"(0x[0-9a-f]+|[0-9]+)";
            var matches = Regex.Matches(lines, @"^[ \t]*(?:" + names + @")\s*(?:\([^()]*\))?\s*:\s*(?:ORIGIN|ORG|O)\s*=\s*" +
                number + @"\s*,\s*(?:LENGTH|LEN|L)\s*=\s*" + number + @"[ \t]*([KM]?)(?:B)?[ \t]*;?[ \t]*\r?$",
                RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (matches.Count != 1)
            {
                throw Invalid();
            }
            var fields = matches[0].Groups;
            var start = Number(fields[1].Value);
            var bytes = (ulong)Number(fields[2].Value) * (fields[3].Value.ToUpperInvariant() switch
            {
                "K" => 1024u,
                "M" => 1048576u,
                _ => 1u
            });
            if (bytes is 0 or > uint.MaxValue || start + bytes > 1UL << 32)
            {
                throw Invalid();
            }
            return (start, (uint)bytes, matches[0]);
        }

        uint Number(string value)
        {
            var hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            return uint.TryParse(hex ? value.AsSpan(2) : value.AsSpan(), hex ? NumberStyles.HexNumber : NumberStyles.None,
                CultureInfo.InvariantCulture, out var result) ? result : throw Invalid();
        }

        StudioXException Invalid() => new("VENDOR_MEMORY", $"无法从 {linkerScript} 确认唯一的 Flash 和 RAM 起址与容量。请核对 GCC 链接脚本的 MEMORY 常量。");
    }

    internal static void Validate(string root, VendorBuildPlan plan)
    {
        if (plan.Sources.Length is 0 or > 4096 || plan.IncludeDirectories.Length > 512 || plan.Defines.Length > 512 ||
            !plan.Sources.Contains(plan.EntryFile, StringComparer.OrdinalIgnoreCase) ||
            plan.Sources.Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Sources.Length ||
            plan.Sources.Any(s => Path.GetExtension(s) is not (".c" or ".S" or ".s") &&
                (plan.Mdk is null || !VendorBuildPlan.IsCpp(s))) ||
            !plan.LinkerScript.EndsWith(".ld", StringComparison.OrdinalIgnoreCase))

        {
            throw new StudioXException("VENDOR_SOURCES", "需要明确的 C 源文件、GCC 启动汇编和链接脚本。请检查导出文件及重复项。");
        }
        foreach (var file in plan.Sources)
        {
            Check(file, false);
        }
        if (plan.Mdk is null)
        {
            Check(plan.LinkerScript, false);
        }
        else
        {
            Check(plan.Mdk.OriginalStartup, false);
            foreach (var library in plan.Mdk.Libraries)
            {
                Check(library.RelativePath, false);
            }
            foreach (var path in plan.Mdk.AssemblySources.Keys)
            {
                Check(path, false);
            }
        }
        foreach (var directory in plan.IncludeDirectories)
        {
            Check(directory, true);
        }

        // 不能把工程文件里的任意命令行透传给 CMake、编译器或 Ninja。
        if (!plan.CpuFlags.Contains("-mthumb") || plan.CpuFlags.Count(item => item.StartsWith("-mcpu=", StringComparison.Ordinal)) != 1 ||
            plan.CpuFlags.Count(item => item.StartsWith("-mfpu=", StringComparison.Ordinal)) > 1 ||
            plan.CpuFlags.Count(item => item.StartsWith("-mfloat-abi=", StringComparison.Ordinal)) > 1 ||
            plan.CpuFlags.Any(flag => !Regex.IsMatch(flag, @"\A-m(?:thumb|cpu=cortex-m(?:0plus|[0-9]+\+?)|fpu=[a-zA-Z0-9_.-]+|float-abi=(?:hard|softfp|soft))\z")) ||
            plan.Defines.Any(macro => macro.Length > 512 || !Regex.IsMatch(macro, @"\A[A-Za-z_][A-Za-z_0-9]*(?:=[A-Za-z0-9_+./():*-]+)?\z")) ||
            !Regex.IsMatch(plan.Standard, @"\A(?:gnu|c)(?:90|99|11|17|23)\z") ||
            !Regex.IsMatch(plan.Optimization, @"\A-O(?:[0-3sgz]|fast)\z"))

        {
            throw new StudioXException("VENDOR_OPTIONS", "厂商工程包含无法安全映射的宏、内核或编译选项。");
        }
        if (plan.Mdk is not null)
        {
            return;
        } // MDK 的链接布局由已核实的目标区域生成，不读取外部 .ld。
        if (ReadMemory(root, plan.LinkerScript, plan.TcmLayout, out var generated)
                != (plan.FlashOrigin, plan.FlashBytes, plan.RamOrigin, plan.RamBytes) || generated != plan.PrivateLinkerScript)

        {
            throw new StudioXException("VENDOR_MEMORY", "导出工程与链接脚本的内存布局不一致。");
        }

        void Check(string path, bool directory)
        {
            if (directory && path == ".")
            {
                return;
            }
            if (path.Length == 0 || path.Any(c => char.IsControl(c) || "$;[]\"%&|<>^!#".Contains(c)) ||
                path.Split('/')[0].ToLowerInvariant() is ".build" or ".studiox" or ".git" || path.Contains('\\'))

            {
                throw new StudioXException("VENDOR_PATH", "不支持此工程输入路径 " + path);
            }
            var full = PathBoundary.Resolve(root, path);
            if (directory && plan.Mdk != null && !File.Exists(full))
            {
                return;
            }
            if (!(directory ? Directory.Exists(full) : File.Exists(full)))

            {
                throw new StudioXException("VENDOR_INPUT", "导出工程缺少 " + path + "。请先在厂商工具中生成完整代码。");
            }
        }
    }
}
