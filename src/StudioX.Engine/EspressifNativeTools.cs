namespace StudioX.Engine;

using System.Text;
using StudioX.Foundation;

/// <summary>保留目标编译器文件名，在 CMake 检测与引导程序子工程中绑定同一组已锁定工具。</summary>
internal static class EspressifNativeTools
{
    internal const int Revision = 11;
    internal static int RevisionFor(string? compilerLauncher) => Revision + (compilerLauncher is null ? 0 : 2);

    internal static async Task<string[]> PrepareAsync(string build, ResolvedToolset tools, EspressifProjectSettings sdk,
        CancellationToken token, string? compilerLauncher = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }
        var target = tools.ForEspressifTarget(sdk.Target);
        var xtensa = EspressifXtensaBinding.Create(tools, sdk);
        var hook = PathBoundary.Resolve(build, "studiox-native-tools.cmake");
        var script = new StringBuilder("# StudioX generated native paths; keep compiler basenames and SDK flags.\n");
        await AppendOptionalRomSymbolsAsync(script, tools, token);
        if (compilerLauncher is not null)
        {
            AppendCompilerLauncher(script, EspressifNativePath.ForExecutable(compilerLauncher).Replace('\\', '/'));
        }
        if (xtensa is not null || compilerLauncher is not null)
        {
            // IDF 会并行运行主工程和引导程序的 Ninja。限制默认编译峰值，保留工程明确声明的任务池。
            script.AppendLine($$"""
                if(CMAKE_GENERATOR STREQUAL "Ninja" AND NOT DEFINED CMAKE_JOB_POOL_COMPILE AND NOT DEFINED CMAKE_JOB_POOLS)
                    get_property(_studiox_has_pools GLOBAL PROPERTY JOB_POOLS SET)
                    if(NOT _studiox_has_pools)
                        if(BOOTLOADER_BUILD OR CMAKE_PROJECT_NAME STREQUAL "bootloader")
                            set(CMAKE_JOB_POOLS studiox_compile={{BuildParallelism.BootloaderJobs}})
                        else()
                            set(CMAKE_JOB_POOLS studiox_compile={{BuildParallelism.EspJobs}})
                        endif()
                        set(CMAKE_JOB_POOL_COMPILE studiox_compile)
                    endif()
                endif()
                """);
        }
        var sdkDirectory = tools.ResourceDirectory("idf").Replace('\\', '/');
        var nativeSdkDirectory = EspressifNativePath.For(tools.ResourceDirectory("idf")).Replace('\\', '/');
        // IDF 的链接片段收集会按空格拆分绝对 SDK 路径，蓝牙控制器片段因此成为不存在的依赖。
        // 只在生成的 hook 中绑定已锁定 SDK 的原生目录，不改写共享 SDK 或用户片段。
        script.Append("if(COMMAND __ldgen_add_fragment_files AND NOT COMMAND ___ldgen_add_fragment_files)\n" +
            "  function(__ldgen_add_fragment_files _studiox_native_fragments)\n" +
            $"    string(REPLACE \"{sdkDirectory}/\" \"{nativeSdkDirectory}/\" _studiox_native_fragments \"${{_studiox_native_fragments}}\")\n" +
            "    ___ldgen_add_fragment_files(\"${_studiox_native_fragments}\")\n" +
            "  endfunction()\n" +
            "endif()\n");
        foreach (var (variable, role) in new (string, string)[]
        {
            ("CMAKE_C_COMPILER", "gcc"), ("CMAKE_CXX_COMPILER", "gxx"), ("CMAKE_ASM_COMPILER", "gcc"),
            ("CMAKE_AR", "ar"), ("CMAKE_RANLIB", "ranlib"), ("CMAKE_OBJCOPY", "objcopy"), ("CMAKE_OBJDUMP", "objdump")
        })
        {
            if (!target.Manifest.Executables.ContainsKey(role))
            {
                continue;
            }
            var executable = xtensa is null ? target.Tool(role) : role switch
            {
                "gcc" => xtensa.Gcc,
                "gxx" => xtensa.Gxx,
                _ => target.Tool(role)
            };
            var path = EspressifNativePath.ForExecutable(executable).Replace('\\', '/');
            // 两种绑定都写，避免 CMP0126 政策及已有缓存重新恢复带空格的规范路径。
            script.AppendLine($"set({variable} \"{path}\")");
            script.AppendLine($"set({variable} \"{path}\" CACHE FILEPATH \"StudioX locked native tool\" FORCE)");
        }
        if (xtensa is not null)
        {
            // 保留裸 SO 名作为 GCC 多库选择键；绝对配置文件由本次进程环境绑定，不能把 -mdynconfig 改成绝对路径丢失多库。
            // IDF 5.5 会把上次缓存的 FLAGS 再导入 toolchain/*flags。旧缓存已包含本项时，
            // 仅移除 SDK 生成的响应文件中完全相同的一项。保留其他选项及冲突配置的原始诊断。
            script.AppendLine($$"""
                if(COMMAND idf_toolchain_remove_flags AND DEFINED IDF_TOOLCHAIN_BUILD_DIR)
                    file(REAL_PATH "${IDF_TOOLCHAIN_BUILD_DIR}" _studiox_flags_dir)
                    file(REAL_PATH "${CMAKE_BINARY_DIR}/toolchain" _studiox_expected_dir)
                    if(_studiox_flags_dir STREQUAL _studiox_expected_dir)
                        foreach(_studiox_flags_file IN ITEMS cflags cxxflags asmflags)
                            if(EXISTS "${_studiox_flags_dir}/${_studiox_flags_file}")
                                file(STRINGS "${_studiox_flags_dir}/${_studiox_flags_file}" _studiox_previous
                                     REGEX "^-mdynconfig={{xtensa.ConfigName.Replace(".", "[.]")}}$")
                                if(_studiox_previous)
                                    idf_toolchain_remove_flags(COMPILE_OPTIONS "^-mdynconfig={{xtensa.ConfigName.Replace(".", "[.]")}}$")
                                    break()
                                endif()
                            endif()
                        endforeach()
                    endif()
                endif()
                """);
            foreach (var language in new[] { "C", "CXX", "ASM" })
            {
                script.AppendLine($"if(NOT \" ${{CMAKE_{language}_FLAGS}} \" MATCHES \" -mdynconfig={xtensa.ConfigName.Replace(".", "[.]")} \")");
                script.AppendLine($"  string(APPEND CMAKE_{language}_FLAGS \" -mdynconfig={xtensa.ConfigName}\")");
                script.AppendLine("endif()");
            }
        }
        // IDF 的旧 Git 版本探测在新建但尚无提交的仓库中会读取不存在的 head-ref。
        // 返回 SDK 既有的“无提交版本”状态，让 IDF 自己保留用户版本来源及默认值；不设置 PROJECT_VER。
        script.Append("if(COMMAND get_git_head_revision AND NOT COMMAND _get_git_head_revision)\n" +
            "  function(get_git_head_revision _refspecvar _hashvar _repo_dir)\n" +
            "    if(EXISTS \"${_repo_dir}/.git\" AND GIT_EXECUTABLE)\n" +
            "      execute_process(COMMAND \"${GIT_EXECUTABLE}\" symbolic-ref --quiet HEAD WORKING_DIRECTORY \"${_repo_dir}\"\n" +
            "        RESULT_VARIABLE _studiox_native_branch_result OUTPUT_VARIABLE _studiox_native_branch OUTPUT_STRIP_TRAILING_WHITESPACE)\n" +
            "      if(_studiox_native_branch_result EQUAL 0)\n" +
            "        execute_process(COMMAND \"${GIT_EXECUTABLE}\" show-ref --verify --quiet \"${_studiox_native_branch}\"\n" +
            "          WORKING_DIRECTORY \"${_repo_dir}\" RESULT_VARIABLE _studiox_native_ref_result)\n" +
            "        if(_studiox_native_ref_result EQUAL 1)\n" +
            "          set(${_refspecvar} \"${_studiox_native_branch}\" PARENT_SCOPE)\n" +
            "          set(${_hashvar} \"HEAD-HASH-NOTFOUND\" PARENT_SCOPE)\n" +
            "          message(STATUS \"StudioX: Git repository has no commits; skipping revision lookup.\")\n" +
            "          return()\n" +
            "        endif()\n" +
            "      endif()\n" +
            "    endif()\n" +
            "    _get_git_head_revision(\"${_refspecvar}\" \"${_hashvar}\" \"${_repo_dir}\")\n" +
            "    set(${_refspecvar} \"${${_refspecvar}}\" PARENT_SCOPE)\n" +
            "    set(${_hashvar} \"${${_hashvar}}\" PARENT_SCOPE)\n" +
            "  endfunction()\n" +
            "endif()\n");
        // IDF 只通过 EXTRA_CMAKE_ARGS 向 bootloader 传递额外参数；主工程成功不能掩盖子工程仍走短文件名。
        script.Append("if(COMMAND idf_build_set_property AND TARGET __idf_build_target AND NOT BOOTLOADER_BUILD)\n" +
            "  idf_build_get_property(_studiox_native_extra EXTRA_CMAKE_ARGS)\n" +
            "  set(_studiox_native_early \"-DCMAKE_PROJECT_TOP_LEVEL_INCLUDES=${CMAKE_CURRENT_LIST_FILE}\")\n" +
            "  if(NOT _studiox_native_early IN_LIST _studiox_native_extra)\n" +
            "    idf_build_set_property(EXTRA_CMAKE_ARGS \"${_studiox_native_early}\" APPEND)\n" +
            "  endif()\n" +
            "  foreach(_studiox_native_language C CXX ASM)\n" +
            "    set(_studiox_native_override \"-DCMAKE_USER_MAKE_RULES_OVERRIDE_${_studiox_native_language}=${CMAKE_CURRENT_LIST_FILE}\")\n" +
            "    if(NOT _studiox_native_override IN_LIST _studiox_native_extra)\n" +
            "      idf_build_set_property(EXTRA_CMAKE_ARGS \"${_studiox_native_override}\" APPEND)\n" +
            "    endif()\n" +
            "  endforeach()\n" +
            "endif()\n");
        await WriteHookAsync(hook, Encoding.UTF8.GetBytes(script.ToString()), token);
        var nativeHook = EspressifNativePath.ForProject(hook).Replace('\\', '/');
        // 编译器身份检测早于 MAKE_RULES_OVERRIDE；先在 SDK 开发环境组件读完、语言启用前绑定原生路径。
        return new[] { "-D", "CMAKE_PROJECT_TOP_LEVEL_INCLUDES=" + nativeHook }
            .Concat(new[] { "C", "CXX", "ASM" }.SelectMany(language => new[] { "-D", "CMAKE_USER_MAKE_RULES_OVERRIDE_" + language + "=" + nativeHook })).ToArray();
    }

    // 部分 IDF 组件没有随附可选的 ROM ELF。原生脚本在此情况下抛出异常，随后 CMake
    // 将 rom_symbols 置空。仅在本次生成的 hook 里提前走这个分支，保留连接、程序及引导程序符号。
    private static async Task AppendOptionalRomSymbolsAsync(StringBuilder script, ResolvedToolset tools, CancellationToken token)
    {
        var relative = tools.Manifest.ResourceDirectories!["idf"] + "/tools/cmake/gdbinit.cmake";
        if (!tools.Manifest.Sha256.TryGetValue(relative, out var hash))
        {
            return;
        }
        var bytes = await File.ReadAllBytesAsync(PathBoundary.Resolve(tools.RootDirectory, relative), token);
        if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase))

        {
            throw new StudioXException("TOOL_HASH", "ESP-IDF 的 GDB 初始化模块已变更：" + relative);
        }
        var source = Encoding.UTF8.GetString(bytes).ReplaceLineEndings("\n");
        const string optional = """
                execute_process(
                    COMMAND python "${idf_path}/components/esp_rom/gen_gdbinit.py" ${IDF_TARGET}
                    OUTPUT_VARIABLE rom_symbols
                    RESULT_VARIABLE result
                )
                if(NOT result EQUAL 0)
                    set(rom_symbols)
                    message(WARNING "Error while generating esp_rom gdbinit")
                endif()
        """;
        // 不认识的 SDK 保留原逻辑和诊断，不重写通用 execute_process 或其他组件命令。
        var start = source.IndexOf("function(__generate_gdbinit)", StringComparison.Ordinal);
        const string endMarker = "\nendfunction()";
        if (start < 0)
        {
            return;
        }
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        if (end < 0)
        {
            return;
        }
        var function = source[start..(end + endMarker.Length)];
        var block = optional.ReplaceLineEndings("\n");
        if (!function.Contains(block, StringComparison.Ordinal))
        {
            return;
        }
        script.AppendLine("if(COMMAND __generate_gdbinit AND NOT COMMAND ___generate_gdbinit AND NOT DEFINED ENV{ESP_ROM_ELF_DIR})");
        script.AppendLine(function.Replace(block, """
                set(rom_symbols)
                message(STATUS "StudioX: 当前组件未提供 ${IDF_TARGET} 的 ROM ELF，GDB 初始化跳过 ROM 符号，保留应用和引导程序符号。")
        """, StringComparison.Ordinal));
        script.AppendLine("endif()");
    }

    // 引导程序和主工程都把这些文件列为 CMake 的输入，重复写相同内容会使两个构建图都失效。
    internal static async Task WriteHookAsync(string path, byte[] content, CancellationToken token)
    {
        if (File.Exists(path) && new FileInfo(path).Length == content.Length &&
            (await File.ReadAllBytesAsync(path, token)).AsSpan().SequenceEqual(content))

        {
            return;
        }
        await File.WriteAllBytesAsync(path, content, token);
    }

    // 主工程、引导程序与语言初始化共用此 hook。只包装编译命令，保留 File API 和 C/C++ 编译数据库中的 GCC 身份。
    private static void AppendCompilerLauncher(StringBuilder script, string launcher)
    {
        script.AppendLine($$$"""
            set(_studiox_launcher [==[{{{launcher}}}]==])
            foreach(_studiox_var IN ITEMS CMAKE_C_COMPILER_LAUNCHER CMAKE_CXX_COMPILER_LAUNCHER)
                if(NOT "${${_studiox_var}}" STREQUAL "" AND NOT "${${_studiox_var}}" STREQUAL "${_studiox_launcher}")
                    message(FATAL_ERROR "StudioX: conflicting compiler launcher in ${_studiox_var}")
                endif()
                set(${_studiox_var} "${_studiox_launcher}" CACHE STRING "StudioX protected compiler launcher" FORCE)
                set(${_studiox_var} "${_studiox_launcher}")
            endforeach()
            list(APPEND CMAKE_TRY_COMPILE_PLATFORM_VARIABLES CMAKE_C_COMPILER_LAUNCHER CMAKE_CXX_COMPILER_LAUNCHER)
            list(REMOVE_DUPLICATES CMAKE_TRY_COMPILE_PLATFORM_VARIABLES)

            # 仅在 IDF 的正式目标上启用链接隔离。CMake 的 ABI 探测没有使用 IDF 链接参数。
            get_property(_studiox_try GLOBAL PROPERTY IN_TRY_COMPILE)
            if(NOT _studiox_try)
                foreach(_studiox_var IN ITEMS CMAKE_C_LINKER_LAUNCHER CMAKE_CXX_LINKER_LAUNCHER)
                    if(NOT "${${_studiox_var}}" STREQUAL "" AND NOT "${${_studiox_var}}" STREQUAL "${_studiox_launcher};--link")
                        message(FATAL_ERROR "StudioX: conflicting linker launcher in ${_studiox_var}")
                    endif()
                    set(${_studiox_var} "${_studiox_launcher};--link")
                endforeach()
            endif()

            # CMake 3.30 不支持 ASM_COMPILER_LAUNCHER。沿用该 SDK 的默认汇编规则，多次加载也只加一次前缀。
            set(_studiox_asm "<CMAKE_ASM_COMPILER> <DEFINES> <INCLUDES> <FLAGS> -o <OBJECT> -c <SOURCE>")
            set(_studiox_asm_rule "\"${_studiox_launcher}\" ${_studiox_asm}")
            if(NOT "${CMAKE_ASM_COMPILER_LAUNCHER}" STREQUAL "" OR
                (CMAKE_ASM_COMPILE_OBJECT AND NOT CMAKE_ASM_COMPILE_OBJECT STREQUAL _studiox_asm AND
                 NOT CMAKE_ASM_COMPILE_OBJECT STREQUAL _studiox_asm_rule))
                message(FATAL_ERROR "StudioX: conflicting assembler launcher or rule")
            endif()
            set(CMAKE_ASM_COMPILE_OBJECT "${_studiox_asm_rule}")

            # 工程与组件可在 project() 之后单独替换目标启动器。生成 Ninja 文件前拒绝冲突，避免静默绕开保护。
            if(NOT COMMAND _studiox_check_compiler_launchers)
                function(_studiox_check_compiler_launchers directory)
                    get_property(global_rule GLOBAL PROPERTY RULE_LAUNCH_COMPILE)
                    get_property(directory_rule DIRECTORY "${directory}" PROPERTY RULE_LAUNCH_COMPILE)
                    if(NOT "${global_rule}" STREQUAL "" OR NOT "${directory_rule}" STREQUAL "")
                        message(FATAL_ERROR "StudioX: conflicting RULE_LAUNCH_COMPILE in ${directory}")
                    endif()
                    get_property(global_link GLOBAL PROPERTY RULE_LAUNCH_LINK)
                    get_property(directory_link DIRECTORY "${directory}" PROPERTY RULE_LAUNCH_LINK)
                    if(NOT "${global_link}" STREQUAL "" OR NOT "${directory_link}" STREQUAL "")
                        message(FATAL_ERROR "StudioX: conflicting RULE_LAUNCH_LINK in ${directory}")
                    endif()
                    get_property(targets DIRECTORY "${directory}" PROPERTY BUILDSYSTEM_TARGETS)
                    foreach(item IN LISTS targets)
                        get_property(kind TARGET "${item}" PROPERTY TYPE)
                        if(kind MATCHES "^(EXECUTABLE|(STATIC|SHARED|MODULE|OBJECT)_LIBRARY)$")
                            get_property(rule TARGET "${item}" PROPERTY RULE_LAUNCH_COMPILE)
                            get_property(cc TARGET "${item}" PROPERTY C_COMPILER_LAUNCHER)
                            get_property(cxx TARGET "${item}" PROPERTY CXX_COMPILER_LAUNCHER)
                            if(NOT "${rule}" STREQUAL "" OR NOT "${cc}" STREQUAL [==[{{{launcher}}}]==] OR
                               NOT "${cxx}" STREQUAL [==[{{{launcher}}}]==])
                                message(FATAL_ERROR "StudioX: conflicting compiler launcher on target ${item}")
                            endif()
                        endif()
                        get_property(is_try GLOBAL PROPERTY IN_TRY_COMPILE)
                        if(NOT is_try AND kind MATCHES "^(EXECUTABLE|(SHARED|MODULE)_LIBRARY)$")
                            get_property(link_rule TARGET "${item}" PROPERTY RULE_LAUNCH_LINK)
                            get_property(cl TARGET "${item}" PROPERTY C_LINKER_LAUNCHER)
                            get_property(cxxl TARGET "${item}" PROPERTY CXX_LINKER_LAUNCHER)
                            if(NOT "${link_rule}" STREQUAL "" OR NOT "${cl}" STREQUAL [==[{{{launcher}}};--link]==] OR
                               NOT "${cxxl}" STREQUAL [==[{{{launcher}}};--link]==])
                                message(FATAL_ERROR "StudioX: conflicting linker launcher on target ${item}")
                            endif()
                        endif()
                    endforeach()
                    get_property(children DIRECTORY "${directory}" PROPERTY SUBDIRECTORIES)
                    foreach(child IN LISTS children)
                        _studiox_check_compiler_launchers("${child}")
                    endforeach()
                endfunction()
                cmake_language(DEFER CALL _studiox_check_compiler_launchers "${CMAKE_CURRENT_SOURCE_DIR}")
            endif()
            """);
    }
}
