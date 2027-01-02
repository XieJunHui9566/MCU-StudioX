namespace StudioX.Engine;

using StudioX.Foundation;

internal static class VendorCMake
{
    // GCC 的系统头路径也会写入 DWARF。只对已识别的交叉工具链使用独立的虚拟根，
    // 调试时再指向当前锁定的组件，不能与工程中的同名头文件混在一起。
    internal const string ArmGccPrefix = "/__studiox_arm_gcc__";

    // -fdebug-prefix-map 不处理 __FILE__ 等宏。目录级选项也覆盖移植层和生成的辅助库。
    // 后声明的映射优先，构建目录位于工程内外时都使用相同的相对路径。
    private const string MdkPaths = $$"""
        get_filename_component(SX_GCC_BIN "${CMAKE_C_COMPILER}" DIRECTORY)
        get_filename_component(SX_GCC_ROOT "${SX_GCC_BIN}" DIRECTORY)
        if(IS_DIRECTORY "${SX_GCC_ROOT}/arm-none-eabi/include" AND IS_DIRECTORY "${SX_GCC_ROOT}/lib/gcc/arm-none-eabi")
            add_compile_options("-ffile-prefix-map=${SX_GCC_ROOT}={{ArmGccPrefix}}")
        endif()
        add_compile_options("-ffile-prefix-map=${SX_ROOT}=." "-ffile-prefix-map=${CMAKE_CURRENT_BINARY_DIR}=.")
        """;

    // Win32 汇编器不能可靠创建含非 ASCII 字符的 .obj。保持源文件可编辑，让 CMake 只在
    // 构建目录生成英文编译单元。#line 用于错误定位，前缀映射同时覆盖 __BASE_FILE__ 和 DWARF。
    private const string UnitFunction = """
        function(sx_source out relative extension)
            set(src "${SX_ROOT}/${relative}")
            set(unit "${CMAKE_CURRENT_BINARY_DIR}/mdk-unit-${out}${extension}")
            set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${src}")
            get_filename_component(folder "${src}" DIRECTORY)
            file(READ "${src}" text)
            string(ASCII 239 187 191 bom)
            string(REGEX REPLACE "^${bom}" "" text "${text}")
            string(PREPEND text "#line 1 \"${src}\"\n")
            if(EXISTS "${unit}")
                file(READ "${unit}" old)
            endif()
            if(NOT EXISTS "${unit}" OR NOT text STREQUAL old)
                file(WRITE "${unit}" "${text}")
            endif()
            set_source_files_properties("${unit}" PROPERTIES COMPILE_OPTIONS
                "-iquote;${folder};-ffile-prefix-map=${unit}=./${relative}")
            set(${out} "${unit}" PARENT_SCOPE)
        endfunction()
        """;

    private static string MapUnitNames(ref string inputs)
    {
        if (System.Text.Ascii.IsValid(inputs))
        {
            return "";
        }
        const string prefix = "\"${SX_ROOT}/";
        var entries = inputs.Split('\n');
        var units = new System.Text.StringBuilder();
        for (var i = 0; i < entries.Length; ++i)
        {
            var line = entries[i].TrimStart();
            // 其他移植规则已经处理过的源文件使用其原有编译副本。
            if (System.Text.Ascii.IsValid(line) || !line.StartsWith(prefix, StringComparison.Ordinal) || !line.EndsWith('"'))
            {
                continue;
            }
            var source = line[prefix.Length..^1];
            if (units.Length == 0)
            {
                units.AppendLine(UnitFunction);
            }
            var id = "SX_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            units.AppendLine($"sx_source({id} \"{source}\" \"{Path.GetExtension(source)}\")");
            entries[i] = entries[i][..^line.Length] + "\"${" + id + "}\"";
        }
        inputs = string.Join('\n', entries);
        return units.ToString();
    }

    // 仍由厂商导出描述驱动的工程使用私有入口。独立转换后的工程直接配置根目录。
    internal static async Task<string> PrepareAsync(string build, VendorBuildPlan plan, ProjectBuildSettings settings, CancellationToken token)
    {
        var directory = PathBoundary.Resolve(build, "studiox-vendor");
        Directory.CreateDirectory(directory);
        if (plan.PrivateLinkerScript is { } contents)
        {
            var copy = PathBoundary.Resolve(directory, "memory.ld");
            if (!File.Exists(copy) || await File.ReadAllTextAsync(copy, token) != contents)

            {
                await File.WriteAllTextAsync(copy, contents, token);
            }
        }
        var script = Render(plan, settings);
        var entry = PathBoundary.Resolve(directory, "CMakeLists.txt");
        if (!File.Exists(entry) || await File.ReadAllTextAsync(entry, token) != script)

        {
            await File.WriteAllTextAsync(entry, script, token);
        }
        return directory;
    }

    internal static string RenderStandalone(VendorBuildPlan plan, ProjectBuildSettings settings)
    {
        if (!plan.ExportCMake || plan.PrivateLinkerScript != null)

        {
            throw new StudioXException("MDK_OUTPUT", "只有已转换的 MDK 目标可以生成独立 CMake 工程。");
        }
        settings.Validate();
        return Render(plan, settings, standalone: true);
    }

    internal static string Render(VendorBuildPlan plan, ProjectBuildSettings settings) =>
        Render(plan, settings, standalone: false);

    private static string Render(VendorBuildPlan plan, ProjectBuildSettings settings, bool standalone)
    {
        static string Paths(IEnumerable<string> paths) =>
            string.Join("\n    ", paths.Select(p => "\"${SX_ROOT}/" + p + "\""));
        var flags = string.Join(' ', plan.CpuFlags);
        var macros = string.Join(standalone ? "\n    " : " ", plan.Defines.Select(d => "[[" + d + "]]"));
        var linker = plan.PrivateLinkerScript is null ? "${SX_ROOT}/" + plan.LinkerScript : "${CMAKE_CURRENT_SOURCE_DIR}/memory.ld";
        var inputs = Paths(plan.Sources);
        var setup = plan.ExportCMake ? "set(CMAKE_SYSTEM_NAME Generic)\nset(CMAKE_TRY_COMPILE_TARGET_TYPE STATIC_LIBRARY)\n" : "";
        var prefixMaps = plan.ExportCMake ? MdkPaths + "\n" : "";
        var runtime = "";
        var debugPaths = plan.ExportCMake ? "" : " \"-fdebug-prefix-map=${SX_ROOT}=.\" \"-fdebug-prefix-map=${CMAKE_BINARY_DIR}=.\"";
        var libraries = "";
        var fpSetup = "";
        var includes = Paths(plan.IncludeDirectories);
        if (plan.Mdk is { } mdk)
        {
            runtime += LegacyMdkOutput.RuntimeScript(mdk);
            if (mdk.FreeRtos is { } rtos)
            {
                runtime += rtos.Render(ref inputs, ref includes);
            }
            if (mdk.FatFs is { } fatFs)
            {
                runtime += fatFs.Render(ref includes);
            }
            if (mdk.Lvgl is { } lvgl)
            {
                runtime += lvgl.Render(ref inputs);
            }
            if (mdk.Touch is { } touch)
            {
                runtime += touch.Render(ref inputs, "mdk-touch.c");
            }
            if (mdk.Gif is { } gif)
            {
                runtime += gif.Render(ref inputs, "mdk-gif.c");
                // 即便 C 保留了 packed 类型，Cortex-M4 的默认指令选择仍可能产生奇址 LDRH。
                runtime += "set_property(SOURCE \"${CMAKE_CURRENT_BINARY_DIR}/mdk-gif.c\" APPEND PROPERTY COMPILE_OPTIONS -mno-unaligned-access)\n";
            }
            if (mdk.LvglHeap is { } heap)
            {
                runtime += heap.Unit.Render(ref inputs, "mdk-lvgl-heap.c");
            }
            for (var index = 0; index < mdk.AbsoluteData.Length; index++)

            {
                runtime += mdk.AbsoluteData[index].Render(ref inputs, index);
            }
            foreach (var item in mdk.Packed)
            {
                runtime += item.Render(ref inputs, ref includes);
            }
            if (mdk.Retarget is { } retarget)
            {
                runtime += retarget.Render(ref inputs);
            }
            if (mdk.WrapLegacyTypes)
            {
                runtime += LegacyMdkCmsis.StdintGuard + "\n";
                includes = "\"${CMAKE_CURRENT_BINARY_DIR}/mdk-headers\"\n    " + includes;
            }
            if (mdk.SupplyGccHeader)
            {
                runtime += LegacyMdkCmsis.CMake() + "\n";
                includes += "\n    \"${CMAKE_CURRENT_BINARY_DIR}/mdk-cmsis\"";
            }
            for (var index = 0; index < mdk.AssemblySources.Count; index++)

            {
                inputs += "\n    \"" + LegacyMdkOutput.AssemblyPath(index) + "\"";
            }
            // ARMCC 默认提供的数学函数在 GCC 中需显式链接，放在所有用户库之后。
            libraries = "\ntarget_link_libraries(firmware PRIVATE m)";
            if (mdk.Libraries.Length > 0)
            {
                var math = " m";
                if (plan.CpuFlags.Contains("-mfloat-abi=hard"))
                {
                    // 旧版 CMSIS-DSP 使用 ARMCC 的单精度硬浮点入口。放在用户库之后，仅在有未解析调用时链接。
                    // 适配函数沿用原转换器的尾调用优化，避免调试工程在每次 sqrtf 调用时额外压栈。
                    // 主程序仍独立使用用户设置的优化等级，调试符号开关同时作用于两者。
                    // IDE 明确指定优化档位时，所有编译单元均需服从该档位并通过命令校验。
                    fpSetup = """
                        # 浮点适配库默认优先体积，命令行或 IDE 显式选择的档位优先。
                        if(SX_OPTIMIZATION)
                            set(SX_FP_OPTIMIZATION "${SX_OPTIMIZATION}")
                        else()
                            set(SX_FP_OPTIMIZATION -Os)
                        endif()
                        """ + "\n";
                    var fpFlags = standalone ? "${SX_CPU_FLAGS} ${SX_FP_OPTIMIZATION} ${SX_DEBUG}" : flags + " -Os";
                    runtime += """
                        file(CONFIGURE OUTPUT "${CMAKE_CURRENT_BINARY_DIR}/mdk-fp.c" CONTENT [=[
                        extern float sqrtf(float);
                        float __hardfp_sqrtf(float value) { return sqrtf(value); }
                        ]=] @ONLY NEWLINE_STYLE UNIX)
                        add_library(mdk_fp STATIC "${CMAKE_CURRENT_BINARY_DIR}/mdk-fp.c")
                        """ + "\ntarget_compile_options(mdk_fp PRIVATE " + fpFlags + ")\n";
                    math = " mdk_fp m";
                }
                libraries = "\ntarget_link_libraries(firmware PRIVATE " + Paths(mdk.Libraries.Select(lib => lib.RelativePath)) + math + ")";
            }
            inputs += "\n    \"${CMAKE_CURRENT_BINARY_DIR}/mdk-startup.s\"";
            if (mdk.CmsisSource is { } source)

            {
                inputs = inputs.Replace("\"${SX_ROOT}/" + source + "\"", "\"${CMAKE_CURRENT_BINARY_DIR}/mdk-core_cm3.c\"", StringComparison.Ordinal);
            }
            linker = "${CMAKE_CURRENT_BINARY_DIR}/mdk-memory.ld";
        }
        if (standalone)
        {
            var units = MapUnitNames(ref inputs);
            // 用户经常编辑的源文件、头文件目录、宏和选项放在前面。启动向量、链接布局及
            // 移植代码以 CMake 正文保留，永远只在构建目录生成，脱离 IDE 也能重新配置。
            return $$"""
                cmake_minimum_required(VERSION 3.21)
                # 独立 ARM GCC 工程，可直接维护此文件。请保留 firmware 目标及 .elf 输出名。
                # cmake -S . -B cmake-build-gcc -G Ninja
                # cmake --build cmake-build-gcc
                if(CMAKE_CURRENT_SOURCE_DIR STREQUAL CMAKE_CURRENT_BINARY_DIR)
                    message(FATAL_ERROR "Use a separate build directory (-B cmake-build-gcc).")
                endif()
                {{setup}}if(STUDIOX_MANAGED_BUILD)
                    # IDE 构建禁止通过宿主机的包注册表读取或发布依赖。
                    if(CMAKE_FIND_USE_PACKAGE_REGISTRY OR CMAKE_FIND_USE_SYSTEM_PACKAGE_REGISTRY
                       OR CMAKE_EXPORT_PACKAGE_REGISTRY OR NOT CMAKE_EXPORT_NO_PACKAGE_REGISTRY)
                        message(FATAL_ERROR "StudioX builds require isolated CMake package registries")
                    endif()
                endif()
                if(NOT CMAKE_TOOLCHAIN_FILE)
                    if(NOT CMAKE_C_COMPILER)
                        set(CMAKE_C_COMPILER arm-none-eabi-gcc)
                    endif()
                    if(NOT CMAKE_ASM_COMPILER)
                        set(CMAKE_ASM_COMPILER "${CMAKE_C_COMPILER}")
                    endif()
                    if(NOT CMAKE_CXX_COMPILER)
                        set(CMAKE_CXX_COMPILER arm-none-eabi-g++)
                    endif()
                endif()
                project(firmware LANGUAGES C ASM{{(plan.UsesCpp ? " CXX" : "")}})
                set(SX_ROOT "${CMAKE_CURRENT_SOURCE_DIR}")

                # 编译与链接共用 CPU 和 ABI 选项。未指定覆盖参数时使用下方的工程默认值。
                set(SX_CPU_FLAGS {{flags}})
                {{fpSetup}}if(NOT SX_OPTIMIZATION)
                    set(SX_OPTIMIZATION {{settings.OptimizationFlag ?? plan.Optimization}})
                endif()
                if(NOT SX_DEBUG)
                    set(SX_DEBUG {{settings.DebugFlag ?? "-g3"}})
                endif()
                {{prefixMaps}}{{units}}
                # 新增 C 源文件时可直接写相对路径，例如 "Core/Src/app.c"。
                add_executable(firmware
                    {{inputs}}
                )
                target_include_directories(firmware PRIVATE
                    {{(includes.Length == 0 ? "# Core/Inc" : includes)}}
                )
                target_compile_definitions(firmware PRIVATE
                    {{(macros.Length == 0 ? "# APP_FEATURE=1" : macros)}}
                )
                target_compile_options(firmware PRIVATE ${SX_CPU_FLAGS} ${SX_OPTIMIZATION} ${SX_DEBUG}
                    -fsigned-char -ffunction-sections -fdata-sections {{(plan.Mdk != null ? "-Werror=attributes " : "")}}"$<$<COMPILE_LANGUAGE:C>:-std={{plan.Standard}}>")
                set(SX_LINKER_SCRIPT "{{linker}}")
                set_target_properties(firmware PROPERTIES SUFFIX ".elf" LINK_DEPENDS "${SX_LINKER_SCRIPT}")
                target_link_options(firmware PRIVATE ${SX_CPU_FLAGS} "-T${SX_LINKER_SCRIPT}"
                    -Wl,--gc-sections,-Map=firmware.map,-z,noexecstack --specs=nano.specs --specs=nosys.specs){{libraries}}

                # IDE 在构建成功后统一导出并核对固件。命令行构建由 Ninja 跟踪这两个输出。
                if(NOT STUDIOX_MANAGED_BUILD)
                    if(NOT CMAKE_OBJCOPY)
                        find_program(CMAKE_OBJCOPY arm-none-eabi-objcopy HINTS "${SX_GCC_BIN}" REQUIRED)
                    endif()
                    add_custom_command(TARGET firmware POST_BUILD
                        COMMAND "${CMAKE_OBJCOPY}" -O binary firmware.elf firmware.bin
                        COMMAND "${CMAKE_OBJCOPY}" -O ihex firmware.elf firmware.hex
                        BYPRODUCTS firmware.bin firmware.hex
                        WORKING_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}"
                        VERBATIM)
                endif()

                {{ConversionNotes(plan)}}{{runtime}}
                """;
        }
        return $$"""
            cmake_minimum_required(VERSION 3.21)
            {{setup}}project(studiox_vendor LANGUAGES C ASM{{(plan.UsesCpp ? " CXX" : "")}})
            get_filename_component(SX_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/../.." ABSOLUTE)
            {{prefixMaps}}{{runtime}}add_executable(firmware
                {{inputs}})
            set_target_properties(firmware PROPERTIES SUFFIX ".elf" LINK_DEPENDS "{{linker}}")
            target_include_directories(firmware PRIVATE {{includes}})
            target_compile_definitions(firmware PRIVATE {{macros}})
            target_compile_options(firmware PRIVATE {{flags}} {{settings.OptimizationFlag ?? plan.Optimization}} {{settings.DebugFlag ?? "-g3"}}
                -fsigned-char -ffunction-sections -fdata-sections {{(plan.Mdk != null ? "-Werror=attributes " : "")}}"$<$<COMPILE_LANGUAGE:C>:-std={{plan.Standard}}>"{{debugPaths}})
            target_link_options(firmware PRIVATE {{flags}} "-T{{linker}}"
                -Wl,--gc-sections,-Map=firmware.map --specs=nano.specs --specs=nosys.specs){{libraries}}
            """;
    }

    // 将一次性迁移的注意事项和适配规则放在一起，后续不必依赖原工程重建诊断。
    private static string ConversionNotes(VendorBuildPlan plan)
    {
        if (plan.Mdk is not { } mdk)
        {
            return "";
        }
        var notes = new System.Text.StringBuilder("# 下方为导入时生成的启动、链接和兼容性规则。只在构建目录生成适配文件。\n");
        if (mdk.FreeRtos != null)
        {
            notes.AppendLine("# FreeRTOS 使用同版本的 GCC ARM_CM4F 移植层。");
        }
        else if (plan.Sources.Any(p => p.Contains("/portable/RVDS/", StringComparison.OrdinalIgnoreCase)))

        {
            notes.AppendLine("# 若出现 ARMCC 汇编错误，请把 RVDS 移植层换成同版本、同内核的 portable/GCC 文件。");
        }
        if (mdk.SupplyGccHeader || mdk.CmsisSource != null)
        {
            notes.AppendLine("# 旧 CMSIS 使用 GCC 配套头文件或经修正的独占存储约束。");
        }
        if (mdk.WrapLegacyTypes)
        {
            notes.AppendLine("# 旧 USMART 头文件改用 GCC stdint.h。");
        }
        if (mdk.FatFs != null)
        {
            notes.AppendLine("# FatFs 读写计数指针已适配 UINT 和 uint32_t。");
        }
        if (mdk.Packed.Length != 0)
        {
            notes.AppendLine("# ARMCC __packed 声明按 GCC 紧凑布局处理。");
        }
        if (mdk.Retarget != null)
        {
            notes.AppendLine("# 旧版 _sys_exit 空钩子已补充 void 返回类型。");
        }
        if (mdk.Touch != null)
        {
            notes.AppendLine("# 触摸按下标志转为布尔值，保留原始 16 位状态。");
        }
        if (mdk.Gif != null)
        {
            notes.AppendLine("# GIF 解码使用非对齐读取适配。");
        }
        if (mdk.Lvgl != null)
        {
            notes.AppendLine("# LVGL 使用 GCC 兼容的声明和类型。");
        }
        if (mdk.LvglHeap is { } heap)

        {
            notes.AppendLine($"# LVGL 堆移至 0x{heap.Start:X8}–0x{heap.End - 1:X8}（NOLOAD），请核对板载 SRAM 和初始化顺序。");
        }
        if (mdk.AbsoluteData.Length != 0)
        {
            notes.AppendLine("# 固定地址数组由应用初始化，请检查外部存储容量、堆和栈峰值。");
        }
        if (mdk.ExtraRamBytes != 0)
        {
            notes.AppendLine($"# 未自动分配第二 RAM 区（{mdk.ExtraRamBytes / 1024} KiB）。");
        }
        if (mdk.Libraries.Length > 0)
        {
            notes.AppendLine("# 以下为导入时静态库的属性。更换库后请重新核对跨库类型、结构体布局和运行库。");
            foreach (var lib in mdk.Libraries)

            {
                notes.AppendLine($"# {lib.RelativePath} · {lib.TypeSummary}");
            }
        }
        return notes.ToString();
    }
}
