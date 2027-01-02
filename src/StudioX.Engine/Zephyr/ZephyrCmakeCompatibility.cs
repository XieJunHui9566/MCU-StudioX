namespace StudioX.Engine.Zephyr;

/// <summary>通过 CMake 的工程钩子统一 Windows 短路径和真实路径，不修改锁定 SDK。</summary>
internal static class ZephyrCmakeCompatibility
{
    internal static async Task<string> WriteAsync(string cache, CancellationToken token)
    {
        var path = Path.Combine(cache, "studiox-paths.cmake");
        await File.WriteAllTextAsync(path, """
            # SPDX-License-Identifier: Apache-2.0
            # Derived from Zephyr 4.4.2 cmake/modules/extensions.cmake.
            # 容器中不能用 cmd 的重定向创建统计文件。保留原来的 readelf 和参数，
            # 由 CMake 直接打开输出文件，失败仍中止链接后处理。
            if(CMAKE_SCRIPT_MODE_FILE)
              if(NOT CMAKE_ARGC EQUAL 7 OR NOT CMAKE_ARGV4 STREQUAL "-e")
                message(FATAL_ERROR "Unexpected Zephyr readelf arguments")
              endif()
              execute_process(COMMAND "${CMAKE_ARGV3}" "${CMAKE_ARGV4}" "${CMAKE_ARGV5}"
                              OUTPUT_FILE "${CMAKE_ARGV6}" COMMAND_ERROR_IS_FATAL ANY)
              return()
            endif()
            function(studiox_configure_readelf)
              get_target_property(_output bintools readelf_flag_outfile)
              get_target_property(_headers bintools readelf_flag_headers)
              if(_output STREQUAL ">;" AND _headers STREQUAL "-e")
                get_target_property(_readelf bintools readelf_command)
                set_property(TARGET bintools PROPERTY readelf_command
                             "${CMAKE_COMMAND}" -P "${CMAKE_CURRENT_FUNCTION_LIST_FILE}" "${_readelf}")
                set_property(TARGET bintools PROPERTY readelf_flag_outfile "")
              endif()
            endfunction()
            if(CMAKE_HOST_WIN32)
              cmake_language(DEFER CALL studiox_configure_readelf)
            endif()
            # Windows 会在子目录中恢复长路径；计算库名之前先统一两端的真实路径。
            macro(zephyr_library_get_current_dir_lib_name base lib_name)
              file(REAL_PATH "${base}" _studiox_library_base)
              file(REAL_PATH "${CMAKE_CURRENT_LIST_FILE}" _studiox_library_file)
              file(RELATIVE_PATH name "${_studiox_library_base}" "${_studiox_library_file}")
              get_filename_component(name "${name}" DIRECTORY)
              string(REGEX REPLACE "/" "__" name "${name}")
              string(REGEX REPLACE ":" "__" name "${name}")
              string(REGEX REPLACE "~" "-" name "${name}")
              set(${lib_name} "${name}")
            endmacro()
            """ + "\n", token);
        return ZephyrNativePath.Resolve(path);
    }
}
