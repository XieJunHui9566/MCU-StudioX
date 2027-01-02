namespace StudioX.Engine;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;
using Edit = LegacyMdkSourceCopy.Edit;

/// <summary>保留 ARMCC 静态区对齐。绝对地址池和独立数组需核对同源 AC5/AC6 的两组声明。</summary>
internal sealed class LegacyMdkAbsoluteData
{
    private const string Symbol = "[A-Za-z_][A-Za-z_0-9]*";
    private static readonly Regex MemoryModule = new(
        @"alloc|arena|pool|heap|memory|(?:^|[_/])mem(?:$|[_./])|sram|sdram|ccm|buffer|内存|分配|缓存|(?:^|/)(?:main|us?art)\.c$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex ArrayDeclaration = new(
        @"^[ \t]*(?:(?<storage>static)[ \t]+)?(?:(?<align>(?<keyword>__align|__ALIGNED)\((?<bytes>[1-9][0-9]{0,4})\))[ \t]+)?" +
        @"(?<type>" + Symbol + @")[ \t]+(?<name>" + Symbol + @")\[(?<size>" + Symbol + @"|[1-9][0-9]*)\]" +
        @"(?:[ \t]+__attribute__[ \t]*\(\((?:(?<at>at\((?:0x(?<base>[a-fA-F0-9]{8})(?:[ \t]*\+[ \t]*(?<offset>" +
        Symbol + @"))?|(?<macro>" + Symbol + @"))\))|section\(""\.bss\.ARM\.__at_0x(?<fixed>[a-fA-F0-9]{8})""\))\)\))?;[ \t]*$",
        RegexOptions.NonBacktracking);

    private sealed record Row(int Start, Match Match)
    {
        public string this[string key] => Match.Groups[key].Value;
        public Edit Replace(string key, string replacement) =>
            new(Start + Match.Groups[key].Index, Match.Groups[key].Length, replacement);
    }

    internal string Source
    {
        get;
    }
    internal (uint Origin, uint TableOrigin)[] Ranges
    {
        get;
    }
    internal uint[] SingleOrigins
    {
        get;
    }
    internal (uint Origin, uint Bytes)[] SingleArrays
    {
        get;
    }
    private readonly Edit[] edits;
    private readonly string hash;

    private LegacyMdkAbsoluteData(string file, string text, List<Edit> changes, List<(uint, uint)> ranges, List<(uint Origin, uint Bytes)> singles)
    {
        Source = file;
        Ranges = [.. ranges];
        SingleArrays = [.. singles];
        SingleOrigins = [.. singles.Select(i => i.Origin)];
        edits = [.. changes.OrderBy(e => e.Start)];
        hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.Latin1.GetBytes(text)));
    }

    internal static async Task<LegacyMdkAbsoluteData[]> FindAsync(string root, LegacyMdkInputs input, CancellationToken token)
    {
        var result = new List<LegacyMdkAbsoluteData>();
        const int limit = 256 * 1024;
        foreach (var source in input.Sources)
        {
            token.ThrowIfCancellationRequested();
            // 仅检查内存管理、主程序和串口缓冲 C 单元，避免每次打开都重读整套 SDK。
            // 文件名不决定地址或是否可迁移。未识别单元仍由 GCC 诊断，构建时将属性丢失视为错误。
            if (!source.EndsWith(".c", StringComparison.OrdinalIgnoreCase) || !MemoryModule.IsMatch(source))
            {
                continue;
            }
            var path = PathBoundary.Resolve(root, source);
            if (new FileInfo(path) is not { Exists: true, Length: <= limit })
            {
                continue;
            }
            var bytes = await BoundedFile.ReadAllBytesAsync(path, limit, "MDK_ABSOLUTE", token);
            if (bytes.AsSpan().IndexOf("__align("u8) < 0 && bytes.AsSpan().IndexOf("((at("u8) < 0)
            {
                continue;
            }
            if (bytes.AsSpan().Contains((byte)0))
            {
                continue;
            }
            // Latin1 只用于字节到下标的一一映射，CMake 按字节切片，不转码老工程的 GBK 注释。
            var text = Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n");
            var clean = WithoutComments(text);
            var sizes = input.ArmCompiler5 && clean.Contains("((at(0x", StringComparison.Ordinal)
                ? await ReadSizesAsync(root, source, clean, input, token) : null;
            if (Parse(source, text, clean, sizes) is { } entry)
            {
                result.Add(entry);
            }
        }
        return [.. result];
    }

    internal static string WithoutComments(string text) =>
        Regex.Replace(text, @"/\*.*?\*/|//[^\n]*", m => Regex.Replace(m.Value, @"[^\n]+", s => new string(' ', s.Length)),
            RegexOptions.Singleline | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));

    // AC5 的 at(基址 + 容量宏) 按本次目标求值。只读同一编译单元及它直接引用的同名头文件，
    // 不执行预处理器或推测复杂表达式。最终地址仍由 GCC 对实际宏和数组 sizeof 双重断言。
    private static async Task<Dictionary<string, uint>> ReadSizesAsync(string root, string source, string clean,
        LegacyMdkInputs input, CancellationToken token)
    {
        var sizes = new Dictionary<string, uint>(StringComparer.Ordinal);
        var seen = input.Defines.Select(d => d.Split('=', 2)[0]).ToHashSet(StringComparer.Ordinal);
        Collect(clean);
        var header = Path.ChangeExtension(source, ".h");
        var directory = Path.GetDirectoryName(source)!.Replace('\\', '/');
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(clean, """(?m)^[ \t]*#[ \t]*include[ \t]*"(?:\./)?([a-zA-Z0-9_/-]+[.]h)"[ \t]*$""",
            RegexOptions.NonBacktracking))
        {
            var name = match.Groups[1].Value;
            // 只尝试可能落入同名头文件的后缀，避免扫描无关包含目录或重复引用。
            if (!(header.Equals(name, StringComparison.OrdinalIgnoreCase) || header.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase)) ||
                !visited.Add(name))
            {
                continue;
            }
            foreach (var dir in input.IncludeDirectories.Prepend(directory))
            {
                token.ThrowIfCancellationRequested();
                var relative = dir is "" or "." ? name : dir + "/" + name;
                var path = PathBoundary.Resolve(root, relative);
                if (!File.Exists(path))
                {
                    continue;
                }
                const int limit = 256 * 1024;
                if (!relative.Equals(header, StringComparison.OrdinalIgnoreCase) || new FileInfo(path).Length > limit)

                {
                    return sizes;
                }
                var bytes = await BoundedFile.ReadAllBytesAsync(path, limit, "MDK_ABSOLUTE", token);
                Collect(WithoutComments(Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n")));
                return sizes;
            }
        }
        return sizes;

        void Collect(string text)
        {
            foreach (Match item in Regex.Matches(text, @"(?m)^[ \t]*#[ \t]*(define|undef)[ \t]+(" + Symbol + @")([^\n]*)$",
                RegexOptions.NonBacktracking))
            {
                var symbol = item.Groups[2].Value;
                if (!seen.Add(symbol) || item.Groups[1].Value == "undef")
                {
                    sizes.Remove(symbol);
                    continue;
                }
                var bytes = ConstantBytes(item.Groups[3].Value.Trim());
                if (bytes > 0)
                {
                    sizes.Add(symbol, bytes);
                }
            }
        }
    }

    internal static uint ConstantBytes(string expression)
    {
        if (expression.StartsWith('(') && expression.EndsWith(')'))
        {
            expression = expression[1..^1];
        }
        var parts = expression.Split('*', 3, StringSplitOptions.TrimEntries);
        if (parts.Length > 2)
        {
            return 0;
        }
        ulong bytes = 1;
        foreach (var part in parts)
        {
            var literal = part.EndsWith('u') || part.EndsWith('U') ? part[..^1] : part;
            var hex = literal.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if ((!hex && literal.StartsWith('0')) || !uint.TryParse(hex ? literal.AsSpan(2) : literal.AsSpan(),
                hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                return 0;
            }
            bytes *= value;
        }
        return bytes <= uint.MaxValue ? (uint)bytes : 0;
    }

    private static LegacyMdkAbsoluteData? Parse(string source, string text, string clean, Dictionary<string, uint>? sizes)
    {
        var rows = new List<Row>();
        var ac5 = new List<Row>();
        var ac6 = new List<Row>();
        var ranges = new List<(uint, uint)>();
        var singles = new List<(uint Origin, uint Bytes)>();
        var fixedAddresses = new Dictionary<Row, uint>();
        var arm = 0;
        var afterElse = false;
        var position = 0;
        foreach (var line in clean.Split('\n'))
        {
            var start = position;
            position += line.Length + 1;
            var code = line.Trim(' ', '\t');
            if (code.Length == 0)
            {
                continue;
            }
            if (code is "#if !(__ARMCC_VERSION >= 6010050)" or "#if (__ARMCC_VERSION >= 6010050)")
            {
                ac5.Clear();
                ac6.Clear();
                arm = code.Contains('!') ? 5 : 6;
                afterElse = false;
                continue;
            }
            if (arm != 0 && !afterElse && code == "#else")
            {
                afterElse = true;
                arm = arm == 5 ? 6 : 5;
                continue;
            }
            if (arm != 0 && afterElse && code == "#endif")
            {
                Pair();
                arm = 0;
                continue;
            }
            if ((arm == 0 && !code.StartsWith("static", StringComparison.Ordinal)) ||
                line.Length > 1024 || ArrayDeclaration.Match(line) is not { Success: true } declaration)
            {
                arm = 0;
                continue;
            }
            var row = new Row(start, declaration);
            if (arm == 5)
            {
                ac5.Add(row);
            }
            if (arm == 6)
            {
                ac6.Add(row);
            }
            if ((row["storage"] != "" && (row["keyword"] == "__align" || row["at"].Length != 0)) ||
                (arm == 5 && row["at"] != ""))
            {
                rows.Add(row);
            }
        }
        if (rows.Count is 0 or > 64)
        {
            return null;
        }
        var changes = new List<Edit>();
        foreach (var row in rows)
        {
            if (row["keyword"] == "__align")

            {
                changes.Add(row.Replace("align", $"__attribute__((aligned({row["bytes"]})))"));
            }
            if (row["at"].Length == 0)
            {
                continue;
            }
            var section = fixedAddresses.TryGetValue(row, out var address)
                ? $".bss.ARM.__at_0x{address:X8}" : ".studiox.unmapped_at";
            changes.Add(row.Replace("at", $"section(\"{section}\")"));
            if (address != 0 && singles.Any(s => s.Origin == address))
            {
                // 宏可由总线片选等表达式推导，必须由实际预处理环境核对，不在 IDE 中模拟。
                var declared = row["macro"] != "" ? row["macro"] : "0x" + row["base"];
                changes.Add(new(row.Start + row.Match.Value.IndexOf(';') + 1, 0,
                    $" _Static_assert(({declared}) == 0x{address:X8}u && sizeof({row["name"]}) == 0x{ArrayBytes(row):X}u" +
                    $" && 0x{address:X8}u % __alignof__({row["name"]}) == 0, \"MDK absolute array address, size or alignment mismatch\");"));
            }
            if (address != 0 && row["offset"].Length != 0)
            {
                // 链接器可以在输出段中加填充，不能只核对段首。预处理后还要检查大小及实际对象对齐。
                var origin = Hex(row["base"]);
                var pool = fixedAddresses.Single(p => p.Value == origin && p.Key.Start < row.Start).Key;
                var delta = address - origin;
                changes.Add(new(row.Start + row.Match.Value.IndexOf(';') + 1, 0,
                    $" _Static_assert(({row["offset"]}) == 0x{delta:X}u && sizeof({pool["name"]}) == 0x{delta:X}u" +
                    $" && 0x{origin:X}u % __alignof__({pool["name"]}) == 0 && 0x{address:X}u % __alignof__({row["name"]}) == 0," +
                    " \"MDK absolute pool size or alignment mismatch\");"));
            }
        }
        return new(source, text, changes, ranges, singles);

        uint ArrayBytes(Row row)
        {
            var width = row["type"] switch
            {
                "uint8_t" => 1u,
                "uint16_t" => 2u,
                "uint32_t" => 4u,
                _ => 0u
            };
            if (!uint.TryParse(row["size"], NumberStyles.None, CultureInfo.InvariantCulture, out var count))

            {
                count = sizes?.GetValueOrDefault(row["size"]) ?? 0;
            }
            return (ulong)width * count <= uint.MaxValue ? width * count : 0;
        }

        void Pair()
        {
            if (ac5.Count != ac6.Count || ac5.Count > 64 || ac5.Select(r => r["name"]).Distinct().Count() != ac5.Count)
            {
                return;
            }
            foreach (var (a, b) in ac5.Zip(ac6))
            {
                if (a["storage"] != b["storage"] || a["type"] != b["type"] || a["name"] != b["name"] || a["size"] != b["size"] ||
                    a["bytes"] != b["bytes"] || a["keyword"] == "__ALIGNED" || b["keyword"] == "__align" ||
                    a["fixed"] != "" || b["at"] != "" || (a["at"] == "") != (b["fixed"] == ""))
                {
                    return;
                }
            }
            if (ac5 is [var array] && array["at"] != "" && array["offset"] == "" && array["keyword"] == "")
            {
                var address = Hex(ac6[0]["fixed"]);
                var length = ArrayBytes(array);
                if (array["base"] != "" && Hex(array["base"]) != address)
                {
                    return;
                }
                if (address == 0 || length == 0 || (ulong)address + length > 0x100000000UL || fixedAddresses.ContainsValue(address))
                {
                    return;
                }
                fixedAddresses.Add(array, address);
                singles.Add((address, length));
                return;
            }
            if (ac5.Any(r => r["storage"] == ""))
            {
                return;
            }
            for (var i = 0; i < ac5.Count; i++)
            {
                var pool = ac5[i];
                if (pool["base"] == "" || pool["offset"] != "" || pool["type"] != "uint8_t" ||
                    pool["keyword"] != "__align" || Hex(pool["base"]) != Hex(ac6[i]["fixed"]))
                {
                    continue;
                }
                var pair = ac5.Where(m => m["base"] == pool["base"]).ToArray();
                if (pair is not [var first, var table] || first != pool || table["offset"] != pool["size"])
                {
                    continue;
                }
                var origin = Hex(pool["base"]);
                var next = Hex(ac6[ac5.IndexOf(table)]["fixed"]);
                var alignment = uint.Parse(pool["bytes"], CultureInfo.InvariantCulture);
                if (next > origin && sizes != null && sizes.TryGetValue(table["offset"], out var bytes))
                {
                    if (bytes > uint.MaxValue - origin)
                    {
                        continue;
                    }
                    next = origin + bytes;
                }
                if (origin == 0 || next <= origin || !uint.IsPow2(alignment) || origin % alignment != 0 ||
                    fixedAddresses.ContainsValue(origin) || fixedAddresses.ContainsValue(next))
                {
                    continue;
                }
                fixedAddresses.Add(pool, origin);
                fixedAddresses.Add(table, next);
                ranges.Add((origin, next));
            }
        }

        static uint Hex(string number) => uint.Parse(number, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }

    internal string Render(ref string inputs, int index) =>
        new LegacyMdkSourceCopy(Source, hash, edits).Render(ref inputs, $"mdk-abs-{index}.c");
}
