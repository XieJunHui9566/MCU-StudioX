namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>按已核对的板级 SRAM 布局为 LVGL 8 的内置 TLSF 分配私有区，不改用户指定的池和管理表。</summary>
internal sealed record LegacyMdkLvglHeap(uint Pool, uint Table, uint TableEnd, uint Start, uint Bytes,
    LegacyMdkSourceCopy Unit)
{
    // 探索者 F407 V3.4/V3.5 原理图第 3 页 U15，NE3、19 根地址线、16 位数据总线。
    // 只对匹配的板级驱动使用 1 MiB 上限，绝不把 FSMC 片选窗口当成板载容量。
    private const uint Base = 0x68000000;
    private const uint Limit = Base + 1024 * 1024;
    internal uint End => Start + Bytes;

    internal static async Task<LegacyMdkLvglHeap?> TryPlaceAsync(string root, LegacyMdkInputs input,
        LegacyMdkAbsoluteData[] sources, string unit, uint pool, uint table, uint bytes, CancellationToken token)
    {
        if (pool != Base || !input.ArmCompiler5 || !input.Defines.Contains("STM32F407xx") ||
            input.Defines.Any(d => d.Split('=')[0] is "MT_TYPE" or "SRAMEX" or "SRAM_FSMC_NEX" or "SRAM_BASE_ADDR" or
                "MEM3_MAX_SIZE" or "MEM3_BLOCK_SIZE" or "MEM3_ALLOC_TABLE_SIZE" or "LV_MEM_POOL_ALLOC") ||
            sources.SelectMany(s => s.Ranges).Count(r => InBank(r.Origin)) != 1 ||
            sources.SelectMany(s => s.SingleOrigins).Any(InBank))
        {
            return null;
        }

        var allocator = sources.Single(s => s.Ranges.Contains((pool, table))).Source;
        if (input.Sources.Where(s => Path.GetFileName(s).Equals("sram.c", StringComparison.OrdinalIgnoreCase))
                .ToArray() is not [var driver] ||
            !Resolves(driver, "BSP/SRAM/sram.h") || !Resolves(allocator, "MALLOC/malloc.h"))
        {
            return null;
        }

        var notes = Encoding.Latin1.GetBytes(await Read("readme.txt"));
        if (!Board(Encoding.UTF8.GetString(notes)) &&
            !Board(CodePagesEncodingProvider.Instance.GetEncoding(936)!.GetString(notes)))
        {
            return null;
        }
        // 按换行规范化后的文件身份识别已核对的原厂 NE3 初始化、地址线和内存池实现。
        if (Hash(await Read(driver)) != "3D1493E2CDB59075D98C0791EABFFC9FF7FFB9D258560EBC986E18223340AD98" ||
            Hash(await Read(Path.ChangeExtension(driver, ".h"))) != "7619D8C383A03B241604ECCA26CFB4769FB0C088EF730BAF391EC5D775A45FEC" ||
            Hash(await Read(allocator)) != "0C5B62EEE81BD1AE9AED9E2EE38685353E54166009BC45F37636542E7EB4FBCE")
        {
            return null;
        }

        var entry = LegacyMdkAbsoluteData.WithoutComments(await Read(input.EntryFile));
        if (!Regex.IsMatch(entry, @"\bsram_init\s*\(\s*\)\s*;[^{}#]*\bmy_mem_init\s*\(\s*SRAMEX\s*\)\s*;[^{}#]*\blvgl_demo\s*\(\s*\)\s*;",
            RegexOptions.NonBacktracking) || HasDirectAccess(entry))

        {
            return null;
        }
        // 应用有直接寻址或绕过分配器读写 SRAM 时，无法仅由链接段推断可用空间。
        var application = input.EntryFile[..(input.EntryFile.LastIndexOf('/') + 1)];
        foreach (var file in input.Sources)
        {
            if (file == input.EntryFile || file == unit || file == driver || file == allocator ||
                !(file.StartsWith(application, StringComparison.OrdinalIgnoreCase) ||
                    file.Contains("/GUI_APP/", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            var body = await Read(file);
            if (body.Length == 0 || HasDirectAccess(LegacyMdkAbsoluteData.WithoutComments(body)))
            {
                return null;
            }
        }

        var header = LegacyMdkAbsoluteData.WithoutComments(await Read(Path.ChangeExtension(allocator, ".h")));
        if (Layout(header, table, bytes) is not { } layout)
        {
            return null;
        }
        var text = await Read(unit);
        const string call = "tlsf = lv_tlsf_create_with_pool((void *)LV_MEM_ADR, LV_MEM_SIZE);";
        var offset = text.IndexOf(call, StringComparison.Ordinal);
        if (offset < 0 || Hash(text) != "F525012AB29CB68C71A95087D90DE7CBB1FA8DBC04DFF3BE59035E240684CFE4")
        {
            return null;
        }
        // 只在真实的固定堆分支占用空间。若编译时选择不同分支，段大小断言将阻止发布。
        var replacement = $"_Static_assert(LV_MEM_CUSTOM == 0 && LV_MEM_ADR == 0x{pool:X8}u && LV_MEM_SIZE == 0x{bytes:X}u, \"LVGL heap config changed\"); " +
            "static unsigned char sx_lvgl_heap[LV_MEM_SIZE] __attribute__((section(\".bss.sx_lvgl_heap\"),aligned(64),used)); " +
            "tlsf = lv_tlsf_create_with_pool(sx_lvgl_heap, LV_MEM_SIZE);";
        return new(pool, table, layout.TableEnd, layout.Start, bytes,
            new(unit, Hash(text).ToLowerInvariant(), [new(offset, call.Length, replacement)]));

        static bool InBank(uint address) => address >= Base && address < Limit;
        static bool Board(string text) => Regex.IsMatch(text, @"(?m)^[ \t*]*实验平台[：:]\s*正点原子\s*探索者\s*F407开发板\s*$");
        Task<string> Read(string name) => LegacyMdkLvgl.ReadAsync(root, name, token);
        static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.Latin1.GetBytes(value)));

        bool Resolves(string source, string include)
        {
            var directory = Path.GetDirectoryName(source)!.Replace('\\', '/');
            var match = input.IncludeDirectories.Prepend(directory).Select(dir => dir is "." or "" ? include : dir + "/" + include)
                .FirstOrDefault(f => File.Exists(PathBoundary.Resolve(root, f)));
            return Path.ChangeExtension(source, ".h").Equals(match, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static bool HasDirectAccess(string text) =>
        Regex.IsMatch(text, @"\b(?:SRAM_BASE_ADDR|LV_MEM_ADR|sram_(?:read|write)|0[xX]68[0-9a-fA-F]{6}[uUlL]*)\b");

    internal static async Task<bool> InTableAsync(string root, string source, uint pool, uint table, uint address, CancellationToken token)
    {
        if (pool != Base || address >= Limit || !Path.GetFileName(source).Equals("malloc.c", StringComparison.OrdinalIgnoreCase))

        {
            return false;
        }
        var file = await LegacyMdkLvgl.ReadAsync(root, Path.ChangeExtension(source, ".h"), token);
        var end = TableEndAddress(LegacyMdkAbsoluteData.WithoutComments(file), table);
        return end != null && address >= table && address < end;
    }

    internal static (uint TableEnd, uint Start)? Layout(string header, uint table, uint bytes)
    {
        if (bytes == 0 || (bytes & 63) != 0 || TableEndAddress(header, table) is not { } tableEnd)
        {
            return null;
        }
        var start = (tableEnd + 4095u) & ~4095u;
        return (ulong)start + bytes <= Limit ? (tableEnd, start) : null;
    }

    private static uint? TableEndAddress(string header, uint table)
    {
        if (table <= Base || table >= Limit || Value("MT_TYPE") != "uint16_t" || Value("SRAMEX") != "2" ||
            Value("MEM3_ALLOC_TABLE_SIZE") != "MEM3_MAX_SIZE/MEM3_BLOCK_SIZE")
        {
            return null;
        }
        var size = LegacyMdkAbsoluteData.ConstantBytes(Value("MEM3_MAX_SIZE"));
        var block = LegacyMdkAbsoluteData.ConstantBytes(Value("MEM3_BLOCK_SIZE"));
        if (size != table - Base || !uint.IsPow2(block) || size % block != 0)
        {
            return null;
        }
        // 使用活动 AC5 宏计算表长度，不能套用 AC6 分支的旧配置。
        return table + size / block * sizeof(ushort);

        string Value(string key)
        {
            var matches = Regex.Matches(header, @"(?m)^[ \t]*#[ \t]*(define|undef)[ \t]+" + key + @"\b(.*)$");
            return matches is [var item] && item.Groups[1].Value == "define"
                ? Regex.Replace(item.Groups[2].Value, @"[ \t]+", "") : "";
        }
    }

    internal string LinkerSection() => $$"""
          ASSERT(SIZEOF(.mdk_at_{{Pool:X8}}) == 0x{{Table - Pool:X}}, "LVGL external pool size mismatch")
          ASSERT(SIZEOF(.mdk_at_{{Table:X8}}) == 0x{{TableEnd - Table:X}}, "LVGL allocation table size mismatch")
          .mdk_lvgl_heap 0x{{Start:X8}} (NOLOAD) : AT(0x{{Start:X8}}) { KEEP(*(.bss.sx_lvgl_heap)) }
          ASSERT(SIZEOF(.mdk_lvgl_heap) == 0x{{Bytes:X}} && ADDR(.mdk_lvgl_heap) + SIZEOF(.mdk_lvgl_heap) <= 0x{{Limit:X8}}, "LVGL external heap overflow")
        """;
}
