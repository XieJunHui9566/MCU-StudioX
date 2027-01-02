using StudioX.Engine;

internal static class LegacyMdkAbsoluteDataChecks
{
    internal static async Task RunAsync(string root, LegacyMdkInputs input)
    {
        const string source = "static-array-test/pool.c";
        var path = Path.Combine(root, source);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var target = input with
        {
            Sources = [source]
        };
        const string valid = """
            /* 不能作为 CMake 展开的注释 ]=] @UNTRUSTED@ */
            #if !(__ARMCC_VERSION >= 6010050)
            static __align(32) uint8_t bytes[COUNT] __attribute__((at(0x10001000)));
            static uint16_t meta[ITEMS] __attribute__((at(0x10001000 + COUNT)));
            #else
            static __ALIGNED(32) uint8_t bytes[COUNT] __attribute__((section(".bss.ARM.__at_0x10001000")));
            static uint16_t meta[ITEMS] __attribute__((section(".bss.ARM.__at_0x10002000")));
            #endif
            """;
        var pair = (await Find(valid)).Single();
        var script = Render(pair, 7);
        if (pair.Ranges is not [(0x10001000, 0x10002000)] || pair.Source != source ||
            !script.Contains("mdk-abs-7.c") || !script.Contains("sizeof(bytes) == 0x1000u") ||
            !script.Contains("aligned(32)") || script.Contains("UNTRUSTED") || script.Contains(".studiox.unmapped_at"))

        {
            throw new InvalidOperationException("Invalid MDK paired absolute pool conversion.");
        }
        foreach (var mismatch in new[] { valid.Replace("+ COUNT", "+ OTHER"), valid.Replace("__at_0x10001000", "__at_0x10001040"),
            valid.Replace("__ALIGNED(32)", "__ALIGNED(16)"), valid.Replace("__at_0x10002000", "__at_0x10000000"),
            valid.Replace("0x10001000", "0x10001004") })
        {
            var unmatched = (await Find(mismatch)).Single();
            if (unmatched.Ranges.Length != 0 || !Render(unmatched, 0).Contains(".studiox.unmapped_at"))

            {
                throw new InvalidOperationException("MDK mismatched pool address was inferred.");
            }
        }
        if ((await Find("uint8_t exported[16] __attribute__((at(0x10000000)));")).Length != 0 ||
            (await Find("/* static __align(32) uint8_t hidden[16]; */")).Length != 0)

        {
            throw new InvalidOperationException("MDK transformed a non-static or commented declaration.");
        }

        // AC6 分支仍保留原有固定地址，AC5 的有效声明使用当前头文件中的容量。
        var header = Path.ChangeExtension(path, ".h");
        const string include = "#include \"./static-array-test/pool.h\"\n";
        target = target with
        {
            IncludeDirectories = ["."],
            ArmCompiler5 = true
        };
        await File.WriteAllTextAsync(header, "/* #define COUNT 13 */\r\n#define COUNT (50U * 1024) /* bytes */\r\n");
        var ac5 = (await Find(include + valid)).Single();
        var adjusted = Render(ac5, 0);
        if (ac5.Ranges is not [(0x10001000, 0x1000D800)] ||
            !adjusted.Contains("(COUNT) == 0xC800u && sizeof(bytes) == 0xC800u") || !adjusted.Contains("__at_0x1000D800"))

        {
            throw new InvalidOperationException("AC5 static pool did not use the paired macro and compile-time size check.");
        }
        if ((await Find(include + valid.Replace("__at_0x10001000", "__at_0x10001040"))).Single().Ranges.Length != 0 ||
            (await Find(include + valid.Replace("__at_0x10002000", "__at_0x10000000"))).Single().Ranges.Length != 0)

        {
            throw new InvalidOperationException("AC5 pool size overrode an invalid AC6 origin or address order.");
        }
        target = target with
        {
            ArmCompiler5 = false
        };
        if ((await Find(include + valid)).Single().Ranges is not [(0x10001000, 0x10002000)])

        {
            throw new InvalidOperationException("Non-AC5 project accepted the alternate layout.");
        }
        target = target with
        {
            ArmCompiler5 = true
        };
        foreach (var expression in new[] { "fn(50)", "1 << 15", "0177", "0xFFFFFFFF * 2", "500\n#define COUNT 256" })
        {
            await File.WriteAllTextAsync(header, "#define COUNT " + expression);
            if ((await Find(include + valid)).Single().Ranges is not [(0x10001000, 0x10002000)])

            {
                throw new InvalidOperationException("Ambiguous pool size used to relocate the absolute address.");
            }
        }
        await File.WriteAllTextAsync(header, "#define COUNT 0xFFFFFFFF");
        if ((await Find(include + valid)).Single().Ranges.Length != 0)

        {
            throw new InvalidOperationException("AC5 absolute pool overflow accepted.");
        }
        const string standalone = """
            #if (__ARMCC_VERSION >= 6010050)
            uint32_t framebuffer[250000] __attribute__((section(".bss.ARM.__at_0x68000000")));
            #else
            uint32_t framebuffer[250000] __attribute__((at(BANK_BASE)));
            #endif
            """;
        target = target with
        {
            Sources = ["static-array-test/main.c"]
        };
        path = Path.Combine(root, target.Sources.Single());
        var array = (await Find(standalone)).Single();
        var generated = Render(array, 2);
        if (array.SingleOrigins is not [0x68000000] || array.Ranges.Length != 0 ||
            !generated.Contains("_Static_assert((BANK_BASE) == 0x68000000u && sizeof(framebuffer) == 0xF4240u") ||
            !generated.Contains("0x68000000u % __alignof__(framebuffer) == 0") ||
            !generated.Contains("section(\".bss.ARM.__at_0x68000000\")"))

        {
            throw new InvalidOperationException("MDK standalone array did not validate address, size and alignment.");
        }
        foreach (var mismatch in new[] { standalone.Replace("250000] __attribute__((at", "250001] __attribute__((at"),
            standalone.Replace("uint32_t", "custom_t"), standalone.Replace("0x68000000", "0xFFFFFF00"),
            standalone.Replace("#else", "#else\n#define OVERRIDE") })

        {
            if ((await Find(mismatch)).Any(entry => entry.SingleOrigins.Length > 0))

            {
                throw new InvalidOperationException("MDK unmatched or oversized standalone array address accepted.");
            }
        }
        target = target with
        {
            Sources = ["static-array-test/uart.c"]
        };
        path = Path.Combine(root, target.Sources.Single());
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".h"), "#define RX_LEN 120 * 1024");
        var buffer = "#include \"uart.h\"\n" + standalone.Replace("framebuffer[250000]", "rx[RX_LEN]")
            .Replace("uint32_t", "uint8_t").Replace("0x68000000", "0x20001000")
            .Replace("__attribute__((at(BANK_BASE)", "__attribute__ ((at(0x20001000)");
        var serial = (await Find(buffer)).Single();
        if (serial.SingleArrays is not [(0x20001000, 0x1E000)] ||
            !Render(serial, 1).Contains("sizeof(rx) == 0x1E000u") ||
            (await Find(buffer.Replace("at(0x20001000)", "at(0x20001040)"))).Single().SingleArrays.Length != 0)

        {
            throw new InvalidOperationException("MDK fixed-address array did not validate the paired address and header count.");
        }
        await CheckLvglAsync(root, input, ac5);
        await CheckExplorerHeapAsync(root);
        Console.WriteLine("PASS MDK paired static pool and standalone array, LVGL heap overlap, alignment and CMake data boundaries.");

        async Task<LegacyMdkAbsoluteData[]> Find(string text)
        {
            await File.WriteAllTextAsync(path, text);
            return await LegacyMdkAbsoluteData.FindAsync(root, target, default);
        }
    }

    private static async Task CheckExplorerHeapAsync(string root)
    {
        const string header = """
            #define MT_TYPE uint16_t
            #define SRAMEX 2
            #define MEM3_MAX_SIZE 50 * 1024
            #define MEM3_BLOCK_SIZE 32
            #define MEM3_ALLOC_TABLE_SIZE MEM3_MAX_SIZE / MEM3_BLOCK_SIZE
            """;
        if (LegacyMdkLvglHeap.Layout(header, 0x6800C800, 0x32000) is not (0x6800D480, 0x6800E000) ||
            LegacyMdkLvglHeap.Layout(header, 0x6800C800, 0xF2000) is not (0x6800D480, 0x6800E000) ||
            LegacyMdkLvglHeap.Layout(header, 0x6800C800, 0xF2040) != null ||
            LegacyMdkLvglHeap.Layout(header, 0x6800C800, uint.MaxValue - 63) != null ||
            LegacyMdkLvglHeap.Layout(header, 0x6800C804, 0x32000) != null)

        {
            throw new InvalidOperationException("Invalid LVGL memory size, alignment or SRAM limit.");
        }
        foreach (var bad in new[] { header.Replace("uint16_t", "uint32_t"), header.Replace("SIZE 32", "SIZE 0"),
            header.Replace("SIZE 32", "SIZE 31"), header.Replace("/ MEM3_BLOCK_SIZE", "/ 32 + 1"),
            header + "\n#undef MEM3_BLOCK_SIZE", header + "\n#define SRAMEX 1" })

        {
            if (LegacyMdkLvglHeap.Layout(bad, 0x6800C800, 0x32000) != null)

            {
                throw new InvalidOperationException("Unknown allocation table layout accepted.");
            }
        }
        var folder = Directory.CreateDirectory(Path.Combine(root, "heap-checks")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "malloc.h"), header);
        if (!await LegacyMdkLvglHeap.InTableAsync(folder, "malloc.c", 0x68000000, 0x6800C800, 0x6800D47F, default) ||
            await LegacyMdkLvglHeap.InTableAsync(folder, "malloc.c", 0x68000000, 0x6800C800, 0x6800D480, default) ||
            !LegacyMdkLvglHeap.HasDirectAccess("sram_write(data, offset, n);") ||
            !LegacyMdkLvglHeap.HasDirectAccess("#define VIDEO_BUFFER 0X6800E000UL") ||
            LegacyMdkLvglHeap.HasDirectAccess("sram_init(); my_mem_init(SRAMEX);"))

        {
            throw new InvalidOperationException("LVGL allocation table boundary or raw SRAM access missed.");
        }
        var pool = new LegacyMdkRamPool(0x68000000, 0x6800C800, 0x68040000) { Heap = (0x6800D480, 0x6800E000) };
        if (!pool.Contains(0x68000000, 0x40000) || !pool.Contains(0x68000000, 0xD480) ||
            !pool.Contains(0x6800E000, 0x32000) || !pool.Contains(0x6800C800, 0xC80) ||
            pool.Contains(0x68000000, 0xD481) || pool.Contains(0x6800D480, 0x32B80) ||
            pool.Contains(0x6800E000, 0x32004) || pool.Contains(0x6800E000, 0x31FFC))

        {
            throw new InvalidOperationException("Invalid LVGL ELF segment boundaries.");
        }
    }

    private static string Render(LegacyMdkAbsoluteData unit, int index)
    {
        var inputs = "\"${SX_ROOT}/" + unit.Source + "\"";
        return unit.Render(ref inputs, index);
    }

    private static async Task CheckLvglAsync(string root, LegacyMdkInputs input, LegacyMdkAbsoluteData pool)
    {
        const string dir = "static-array-test/gui";
        const string unit = dir + "/src/misc/lv_mem.c";
        Directory.CreateDirectory(Path.Combine(root, dir, "src", "misc"));
        await File.WriteAllTextAsync(Path.Combine(root, unit),
            "#include \"lv_mem.h\"\nvoid lv_mem_init(void){ tlsf = lv_tlsf_create_with_pool((void *)LV_MEM_ADR, LV_MEM_SIZE); }");
        await File.WriteAllTextAsync(Path.Combine(root, dir, "src", "misc", "lv_mem.h"), "#include \"../lv_conf_internal.h\"");
        await File.WriteAllTextAsync(Path.Combine(root, dir, "src", "lv_conf_internal.h"),
            "#if __has_include(\"lv_conf.h\")\n#include \"lv_conf.h\"\n#endif");
        const string config = """
            #if 1
            #ifndef LV_CONF_H
            #define LV_CONF_H
            #define LV_MEM_CUSTOM 0
            #if LV_MEM_CUSTOM == 0
            #define LV_MEM_SIZE (4U * 1024U)
            #define LV_MEM_ADR 0x10000800
            #endif
            #endif
            #endif
            """;
        var target = input with
        {
            Sources = [pool.Source, unit],
            IncludeDirectories = [dir],
            Defines = []
        };
        if (await Check(config) is not { } message || !message.Contains("0x10000800") || !message.Contains("0x1000D7FF"))

        {
            throw new InvalidOperationException("LVGL partially overlapping fixed heap did not identify both ranges.");
        }
        if (await Check(config.Replace("0x10000800", "0x1000D800")) == null)

        {
            throw new InvalidOperationException("LVGL heap may overwrite the allocation table.");
        }
        foreach (var disabled in new[] { config.Replace("#if 1", "#if 0"), config.Replace("CUSTOM 0", "CUSTOM 1"),
            config.Replace("0x10000800", "0"), config.Replace("0x10000800", "0x10000000"), config + "\n#undef LV_MEM_SIZE" })

        {
            if (await Check(disabled) != null)
            {
                throw new InvalidOperationException("LVGL disabled, adjacent or ambiguous heap caused a false alarm.");
            }
        }
        target = target with
        {
            Defines = ["LV_CONF_SKIP"]
        };
        if (await Check(config) != null)
        {
            throw new InvalidOperationException("LVGL skipped configuration used for heap overlap.");
        }
        await File.WriteAllTextAsync(Path.Combine(root, "static-array-test", "lv_conf.h"), config.Replace("#if 1", "#if 0"));
        target = target with
        {
            IncludeDirectories = ["static-array-test", dir],
            Defines = []
        };
        if (await Check(config) != null)
        {
            throw new InvalidOperationException("LVGL inactive configuration copy used for heap overlap.");
        }
        target = target with
        {
            Sources = [pool.Source],
            IncludeDirectories = [dir]
        };
        if (await Check(config) != null)
        {
            throw new InvalidOperationException("LVGL unselected source used for heap overlap.");
        }

        async Task<string?> Check(string text)
        {
            await File.WriteAllTextAsync(Path.Combine(root, dir, "lv_conf.h"), text);
            return (await LegacyMdkLvglMemory.ResolveAsync(root, target, [pool], default)).Warning;
        }
    }
}
