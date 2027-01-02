namespace StudioX.Engine;

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>只转换 CMSIS 的标准 ARMASM 启动模板。按原向量位置生成 GNU 弱别名，不从芯片名猜中断表。</summary>
internal sealed record LegacyMdkRuntime(string TargetName, string OriginalStartup, string Startup, string Linker,
    string? CmsisSource, uint ExtraRamBytes)
{
    internal LegacyMdkLibrary[] Libraries { get; init; } = [];
    internal Dictionary<string, string> AssemblySources { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    internal bool ExportBinary
    {
        get; init;
    }
    internal bool SupplyGccHeader
    {
        get; init;
    }
    internal bool WrapLegacyTypes
    {
        get; init;
    }
    internal LegacyMdkFreeRtos? FreeRtos
    {
        get; init;
    }
    internal LegacyMdkFatFs? FatFs
    {
        get; init;
    }
    internal LegacyMdkPacked[] Packed { get; init; } = [];
    internal LegacyMdkRetarget? Retarget
    {
        get; init;
    }
    internal LegacyMdkLvgl? Lvgl
    {
        get; init;
    }
    internal LegacyMdkSourceCopy? Touch
    {
        get; init;
    }
    internal LegacyMdkSourceCopy? Gif
    {
        get; init;
    }
    internal string? MemoryOverlap
    {
        get; init;
    }
    internal LegacyMdkLvglHeap? LvglHeap
    {
        get; init;
    }
    internal LegacyMdkAbsoluteData[] AbsoluteData { get; init; } = [];
    internal LegacyMdkRamPool[] RamPools { get; init; } = [];

    internal static async Task<LegacyMdkRuntime> CreateAsync(string root, string targetName, LegacyMdkInputs input, CancellationToken token)
    {
        var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, input.Startup), 512 * 1024, "MDK_STARTUP", token);
        var lines = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').Split('\n')
            .Select(s => s.Split(';', 2)[0].Trim()).Where(s => s.Length > 0).ToArray();
        if (lines.Any(s => s.Length > 1024))
        {
            throw Invalid();
        }
        var normalized = lines.Select(s => Regex.Replace(s, @"\s+", " ")).ToArray();
        // 老 ARMASM 允许标号和下一行的指令分开书写。只折叠已知的向量起点和复位过程。
        if (normalized.Contains("__Vectors") || normalized.Contains("Reset_Handler"))

        {
            normalized = string.Join('\n', normalized.Prepend("").Append(""))
                            .Replace("\n__Vectors\nDCD __initial_sp\n", "\n__Vectors DCD __initial_sp\n", StringComparison.Ordinal)
                            .Replace("\nReset_Handler\nPROC\n", "\nReset_Handler PROC\n", StringComparison.Ordinal)
                            .Trim('\n').Split('\n');
        }
        var first = Array.IndexOf(normalized, "__Vectors DCD __initial_sp");
        var end = Array.IndexOf(normalized, "__Vectors_End");
        var reset = Array.IndexOf(normalized, "Reset_Handler PROC");
        var stop = Array.IndexOf(normalized, "ENDP");
        if (first < 0 || end < first + 16 || end > first + 512 || reset < end || stop < reset ||
            normalized.Count(s => s == "Reset_Handler PROC") != 1)
        {
            throw Invalid();
        }
        if (normalized[..first].Any(s => s is not ("PRESERVE8" or "THUMB" or "__initial_sp" or "__heap_base" or
            "__heap_limit" or "Stack_Mem SPACE Stack_Size" or "Heap_Mem SPACE Heap_Size" or
            "AREA STACK, NOINIT, READWRITE, ALIGN=3" or "AREA HEAP, NOINIT, READWRITE, ALIGN=3" or
            "AREA RESET, DATA, READONLY" or "EXPORT __Vectors" or "EXPORT __Vectors_End" or "EXPORT __Vectors_Size") &&
            !s.StartsWith("Stack_Size EQU ") && !s.StartsWith("Heap_Size EQU ")) ||
            normalized[(end + 1)..reset].Any(s => s is not ("__Vectors_Size EQU __Vectors_End - __Vectors" or
                "AREA |.text|, CODE, READONLY" or "ALIGN")))
        {
            throw Invalid();
        }

        // 仅解释已核对的复位序列，不复制源汇编中的额外指令。部分 F407 教学工程在入口先启用 CP10/11。
        var commands = normalized[(reset + 1)..stop].Where(s => !s.StartsWith("IMPORT ", StringComparison.Ordinal) &&
            !s.StartsWith("EXPORT ", StringComparison.Ordinal)).Select(s => s.Replace(" ", "")).ToArray();
        var enableFpu = commands is ["LDRR0,=0xE000ED88", "LDRR1,[R0]", "ORRR1,R1,#(0xF<<20)", "STRR1,[R0]", ..];
        if (enableFpu)
        {
            if (!input.CpuFlags.Contains("-mcpu=cortex-m4") || !input.CpuFlags.Contains("-mfpu=fpv4-sp-d16"))

            {
                throw Invalid();
            }
            commands = commands[4..];
        }
        var systemInit = commands is ["LDRR0,=SystemInit", "BLXR0", "LDRR0,=__main", "BXR0"] or ["BLSystemInit", "B__main"];
        if (!systemInit && !(enableFpu && commands is ["LDRR0,=__main", "BXR0"]))
        {
            throw Invalid();
        }
        var vectors = new List<string> { "__initial_sp" };
        foreach (var line in normalized[(first + 1)..end])
        {
            if (!Regex.IsMatch(line, @"\ADCD (?:0|[A-Za-z_][A-Za-z_0-9]{0,126})\z"))
            {
                throw Invalid();
            }
            vectors.Add(line[4..]);
        }
        if (vectors[1] != "Reset_Handler" || vectors[2] != "NMI_Handler" || vectors[3] != "HardFault_Handler" ||
            vectors.Skip(2).Any(v => v is "Reset_Handler" or "__initial_sp"))
        {
            throw Invalid();
        }
        var weak = normalized.Where(s => s.StartsWith("EXPORT ") && s.EndsWith(" [WEAK]"))
            .Select(s => s.Split(' ')[1]).ToHashSet(StringComparer.Ordinal);
        var handlers = vectors.Skip(2).Where(v => v != "0").Distinct().ToArray();
        if (handlers.Any(v => !weak.Contains(v)))
        {
            throw Invalid();
        }
        var microlib = Array.IndexOf(normalized, "IF :DEF:__MICROLIB");
        if (microlib >= 0 && !normalized[(microlib + 1)..].Select(s => s.Replace(" ", "")).SequenceEqual([
            "EXPORT__initial_sp", "EXPORT__heap_base", "EXPORT__heap_limit", "ELSE", "IMPORT__use_two_region_memory",
            "EXPORT__user_initial_stackheap", "__user_initial_stackheap", "LDRR0,=Heap_Mem",
            "LDRR1,=(Stack_Mem+Stack_Size)", "LDRR2,=(Heap_Mem+Heap_Size)", "LDRR3,=Stack_Mem",
            "BXLR", "ALIGN", "ENDIF", "END"]))
        {
            throw Invalid();
        }
        foreach (var line in normalized.Skip(stop + 1).TakeWhile(s => s != "IF :DEF:__MICROLIB"))
        {
            if (line is "PROC" or "ENDP" or "B ." or "ALIGN" or "END" or "Default_Handler PROC" ||
                line.StartsWith("EXPORT ", StringComparison.Ordinal))
            {
                continue;
            }
            var label = line.EndsWith(" PROC", StringComparison.Ordinal) ? line[..^5] : line.TrimEnd('\\');
            if (!weak.Contains(label))
            {
                throw Invalid();
            }
        }
        var stack = Size("Stack_Size");
        var heap = Size("Heap_Size");
        if (stack == 0 || (stack & 7) != 0 || (ulong)stack + heap >= input.RamBytes ||
            (input.FlashOrigin & 127) != 0 || ((input.RamOrigin | input.RamBytes) & 7) != 0)

        {
            throw new StudioXException("MDK_MEMORY", "请核对向量表对齐、RAM 边界及启动文件的栈和堆预留大小。");
        }

        string? cmsis = null;
        foreach (var path in input.Sources.Where(p => Path.GetFileName(p).Equals("core_cm3.c", StringComparison.OrdinalIgnoreCase)))
        {
            var text = Encoding.Latin1.GetString(await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, path), 1024 * 1024, "MDK_CMSIS", token));
            if (!text.Contains("CMSIS") || !text.Contains("V1.30"))
            {
                continue;
            }
            foreach (var instruction in Exclusive)
            {
                var original = ExclusiveStore(instruction);
                var corrected = original.Replace("=r", "=&r");
                if (text.Split(original).Length + text.Split(corrected).Length != 3)

                {
                    throw new StudioXException("MDK_CMSIS", $"无法确认 {path} 中的 {instruction} 约束，请核对旧 CMSIS 的 GCC 兼容性。");
                }
                if (text.Contains(original))
                {
                    cmsis = path;
                }
            }
        }
        var absolute = await LegacyMdkAbsoluteData.FindAsync(root, input, token);
        var (overlap, lvglHeap) = await LegacyMdkLvglMemory.ResolveAsync(root, input, absolute, token);
        var sections = AbsoluteSections(input, absolute, lvglHeap, out var pools, out var reserved);
        var freeRtos = await LegacyMdkFreeRtos.FindAsync(root, input, token, vectors);
        var runtime = new LegacyMdkRuntime(targetName, input.Startup, Assembly(vectors, handlers, enableFpu, systemInit, reserved != null),
            Memory(input, stack, heap, sections, reserved) + (freeRtos == null ? "" : LegacyMdkFreeRtos.LinkChecks), cmsis, input.ExtraRamBytes)
        {
            FreeRtos = freeRtos,
            FatFs = await LegacyMdkFatFs.FindAsync(root, input, token),
            Packed = await LegacyMdkPacked.FindAsync(root, input, token),
            Retarget = await LegacyMdkRetarget.FindAsync(root, input, token),
            Lvgl = freeRtos == null ? null : await LegacyMdkLvgl.FindAsync(root, input, token),
            Touch = await LegacyMdkTouch.FindAsync(root, input, token),
            Gif = await LegacyMdkGif.FindAsync(root, input, token),
            MemoryOverlap = overlap,
            LvglHeap = lvglHeap,
            AbsoluteData = absolute,
            RamPools = pools,
            Libraries = input.Libraries,
            ExportBinary = input.ExportBinary,
            SupplyGccHeader = await LegacyMdkCmsis.NeedsGccHeaderAsync(root, input, token),
            WrapLegacyTypes = await LegacyMdkCmsis.NeedsStdintGuardAsync(root, input, token)
        };
        foreach (var file in input.AssemblyFiles)

        {
            runtime.AssemblySources.Add(file, await LegacyMdkAssembly.ConvertAsync(root, file, input.CpuFlags, token));
        }
        return runtime;

        uint Size(string key)
        {
            var values = normalized.Where(s => s.StartsWith(key + " EQU ", StringComparison.Ordinal)).ToArray();
            if (values.Length != 1)
            {
                throw Invalid();
            }
            var text = values[0][(key.Length + 5)..];
            var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            return uint.TryParse(hex ? text.AsSpan(2) : text.AsSpan(), hex ? NumberStyles.HexNumber : NumberStyles.None,
                CultureInfo.InvariantCulture, out var value) ? value : throw Invalid();
        }
        StudioXException Invalid() => new("MDK_STARTUP",
            $"无法无损转换 {input.Startup}。需要标准 CMSIS ARMASM 向量表、弱中断定义和 SystemInit、__main 复位顺序，启动定制请人工移植。");
    }

    internal static readonly string[] Exclusive = ["strexb", "strexh", "strex"];
    internal static string ExclusiveStore(string op) =>
        "__ASM volatile (\"" + op + " %0, %2, [%1]\" : \"=r\" (result) : \"r\" (addr), \"r\" (value) );";

    // 固定在片内的普通 BSS 数组仍须零初始化。链接器已回收的数组长度为零，外部 SRAM 不在此处访问。
    private const string ClearReserved = """
            ldr r0, =__sx_ram_array
            ldr r1, =__sx_ram_array_end
        5:  cmp r0, r1
            bhs 6f
            strb r3, [r0]
            adds r0, #1
            b 5b
        6:
        """;

    private static string Assembly(IEnumerable<string> vectors, IEnumerable<string> handlers, bool enableFpu, bool systemInit,
        bool clearReserved) => $$"""
        .syntax unified
        .thumb
        .section .isr_vector,"a",%progbits
        .global __Vectors, __Vectors_End, __Vectors_Size
        __Vectors:
        {{string.Join("\n", vectors.Select(s => ".word " + s))}}
        __Vectors_End:
        .equ __Vectors_Size, __Vectors_End - __Vectors
        .section .text.Reset_Handler,"ax",%progbits
        .global Reset_Handler
        .type Reset_Handler, %function
        .thumb_func
        Reset_Handler:
            {{(enableFpu ? "ldr r0, =0xE000ED88\n    ldr r1, [r0]\n    orr r1, r1, #(0xF << 20)\n    str r1, [r0]\n    dsb\n    isb" : "")}}
            {{(systemInit ? "bl SystemInit" : "")}}
            ldr r0, =_sidata
            ldr r1, =_sdata
            ldr r2, =_edata
        1:  cmp r1, r2
            bhs 2f
            ldr r3, [r0]
            str r3, [r1]
            adds r0, #4
            adds r1, #4
            b 1b
        2:  ldr r1, =_sbss
            ldr r2, =_ebss
            movs r3, #0
        3:  cmp r1, r2
            bhs 4f
            str r3, [r1]
            adds r1, #4
            b 3b
        4:
        {{(clearReserved ? ClearReserved : "")}}
            bl __libc_init_array
            bl main
        7:  b 7b
        .size Reset_Handler, .-Reset_Handler
        .section .text.Default_Handler,"ax",%progbits
        .type Default_Handler, %function
        .thumb_func
        Default_Handler:
            b .
        .global __sx_mdk_default_handler
        .thumb_set __sx_mdk_default_handler, Default_Handler
        {{string.Join("\n", handlers.Select(h => $".weak {h}\n.thumb_set {h}, Default_Handler"))}}
        .section .note.GNU-stack,"",%progbits
        """;

    private static string AbsoluteSections(LegacyMdkInputs input, LegacyMdkAbsoluteData[] sources, LegacyMdkLvglHeap? lvgl,
        out LegacyMdkRamPool[] windows, out (uint Start, uint End)? reserved)
    {
        // 专用内存池由应用初始化，外部 SRAM 在控制器启动前不可由复位例程清零。
        // 对同一源文件两种编译器声明不能相互印证的绝对地址，仅允许链接器回收未引用项。
        var result = new StringBuilder();
        reserved = null;
        var ramEnd = (ulong)input.RamOrigin + input.RamBytes;
        var arrays = sources.SelectMany(item => item.SingleArrays).ToArray();
        var pools = sources.SelectMany(item => item.Ranges)
            .Concat(arrays.Select(a => (Origin: a.Origin, TableOrigin: a.Origin)))
            .OrderBy(item => item.Origin).ToArray();
        if (pools.Length > 16)
        {
            throw new StudioXException("MDK_MEMORY", "绝对地址池超过 16 组，请人工核对链接布局。");
        }
        windows = new LegacyMdkRamPool[pools.Length];
        for (var i = 0; i < pools.Length; i++)
        {
            var (origin, table) = pools[i];
            ulong end = origin switch
            {
                >= 0x60000000 and < 0x70000000 when input.DeclaredCcm != null => (origin & 0xfc000000u) + 0x04000000u,
                >= 0x10000000 and < 0x20000000 when input.DeclaredCcm is { } ccm && origin >= ccm.Origin =>
                    ccm.End,
                _ => 0UL
            };
            if (origin == table && origin > input.RamOrigin && origin < ramEnd)
            {
                // 片内连续 RAM 中的一块固定缓冲区。两侧由链接器分别检查，普通数据与堆栈绝不跨过缓冲区。
                var limit = (ulong)origin + arrays.First(a => a.Origin == origin).Bytes;
                if (reserved != null || limit >= ramEnd || (limit & 7) != 0)

                {
                    throw new StudioXException("MDK_MEMORY", $"无法为片内数组 0x{origin:X8} 安排独立的数据和堆栈区域。");
                }
                reserved = (origin, (uint)limit);
                result.AppendLine($"  __sx_ram_array = 0x{origin:X8};")
                    .AppendLine($"  __sx_ram_array_end = __sx_ram_array + SIZEOF(.mdk_at_{origin:X8});");
                end = limit;
            }
            if (i + 1 < pools.Length)
            {
                end = Math.Min(end, pools[i + 1].Origin);
            }
            if (origin == table)
            {
                var arrayEnd = (ulong)origin + arrays.First(a => a.Origin == origin).Bytes;
                if (arrayEnd > end)

                {
                    throw new StudioXException("MDK_MEMORY", $"固定地址数组 0x{origin:X8} 越界或与其他地址区重叠。");
                }
                end = arrayEnd;
            }
            if (table >= end || origin > table)

            {
                throw new StudioXException("MDK_MEMORY", $"无法确认绝对地址池 0x{origin:X8} 的独立地址范围。");
            }
            if (origin != table)
            {
                Section(origin, table);
            }
            if (lvgl != null && lvgl.Pool == origin)
            {
                if (lvgl.End > end || table != lvgl.Table || lvgl.Start < lvgl.TableEnd)

                {
                    throw new StudioXException("MDK_MEMORY", "LVGL 堆超出板级地址范围或与固定数据重叠。");
                }
                Section(table, lvgl.TableEnd);
                result.AppendLine(lvgl.LinkerSection());
                windows[i] = new(origin, table, lvgl.End)
                {
                    Heap = (lvgl.TableEnd, lvgl.Start)
                };
                continue;
            }
            windows[i] = new(origin, table, end);
            Section(table, end);
        }
        return result.ToString();

        void Section(uint address, ulong limit)
        {
            var name = $".mdk_at_{address:X8}";
            result.AppendLine($"  {name} 0x{address:X8} (NOLOAD) : AT(0x{address:X8}) {{ *(.bss.ARM.__at_0x{address:X8}) }}")
                .AppendLine($"  ASSERT(SIZEOF({name}) <= 0x{limit - address:X}, \"MDK absolute data overflow {name}\")");
        }
    }

    private static string Memory(LegacyMdkInputs input, uint stack, uint heap, string absolute, (uint Start, uint End)? reserved)
    {
        var loadRegion = LegacyMdkCpu.IsSramAddress(input.FlashOrigin) ? "SRAM_LOAD" : "FLASH";
        var dataBytes = reserved?.Start - input.RamOrigin ?? input.RamBytes;
        var stackRegion = reserved == null ? "RAM" : "RAM_TOP";
        var upper = reserved is { } a
            ? $"\n  RAM_TOP (rwx) : ORIGIN = 0x{a.End:X8}, LENGTH = 0x{(ulong)input.RamOrigin + input.RamBytes - a.End:X}"
            : "";
        return $$"""
        ENTRY(Reset_Handler)
        MEMORY {
          {{loadRegion}} (rx) : ORIGIN = 0x{{input.FlashOrigin:X8}}, LENGTH = 0x{{input.FlashBytes:X}}
          RAM (rwx) : ORIGIN = 0x{{input.RamOrigin:X8}}, LENGTH = 0x{{dataBytes:X}}{{upper}}
        }
        __initial_sp = ORIGIN({{stackRegion}}) + LENGTH({{stackRegion}});
        _estack = __initial_sp;
        SECTIONS {
        {{absolute}}
          .mdk_unmapped (NOLOAD) : { *(.studiox.unmapped_at .bss.ARM.__at_* .ARM.__at_* .data.ARM.__at_* .rodata.ARM.__at_*) } > RAM
          ASSERT(SIZEOF(.mdk_unmapped) == 0, "Referenced Keil absolute data requires explicit memory mapping")
          .isr_vector : { KEEP(*(.isr_vector)) } > {{loadRegion}}
          .text : { *(.text*) *(.rodata*) KEEP(*(.init)) KEEP(*(.fini)) } > {{loadRegion}}
          .ARM.extab : { *(.ARM.extab*) } > {{loadRegion}}
          .ARM.exidx : { __exidx_start = .; *(.ARM.exidx*) __exidx_end = .; } > {{loadRegion}}
          /* 静态链接后的构造和析构表仅由启动代码读取，不应给整个代码段附加写权限。 */
          .preinit_array (READONLY) : {
            PROVIDE_HIDDEN(__preinit_array_start = .); KEEP(*(.preinit_array*)) PROVIDE_HIDDEN(__preinit_array_end = .);
          } > {{loadRegion}}
          .init_array (READONLY) : {
            PROVIDE_HIDDEN(__init_array_start = .); KEEP(*(SORT(.init_array.*))) KEEP(*(.init_array)) PROVIDE_HIDDEN(__init_array_end = .);
          } > {{loadRegion}}
          .fini_array (READONLY) : {
            PROVIDE_HIDDEN(__fini_array_start = .); KEEP(*(SORT(.fini_array.*))) KEEP(*(.fini_array)) PROVIDE_HIDDEN(__fini_array_end = .);
          } > {{loadRegion}}
          .data : { . = ALIGN(4); _sdata = .; *(.data*) *(.RamFunc*) . = ALIGN(4); _edata = .; } > RAM AT > {{loadRegion}}
          _sidata = LOADADDR(.data);
          .bss (NOLOAD) : {
            . = ALIGN(4); _sbss = .; __bss_start__ = .; *(.bss*) *(COMMON) . = ALIGN(4); _ebss = .; __bss_end__ = .;
          } > RAM
          .noinit (NOLOAD) : { *(.noinit*) } > RAM
          .heap_stack (NOLOAD) : {
            . = ALIGN(8); end = .; _end = .; __heap_base = .; . += 0x{{heap:X}}; __heap_limit = .; . += 0x{{stack:X}};
          } > {{stackRegion}}
        }
        """;
    }
}
