namespace StudioX.Engine;

using System.Text.Json;
using StudioX.Foundation;

internal static class GraphicalSourcesBuild
{
    internal static VendorBuildPlan MergeVendor(VendorBuildPlan plan, GraphicalSourcesPlan user)
    {
        foreach (var macro in user.Settings.Definitions)
        {
            var name = macro.Split('=')[0];
            if (plan.Defines.Any(d => d != macro && d.Split('=')[0] == name))

            {
                throw new StudioXException("GRAPHICAL_SOURCES", "用户宏与厂商导出配置冲突：" + name);
            }
        }
        return plan with
        {
            Sources = plan.Sources.Union(user.Sources, HostPlatform.PathComparer).ToArray(),
            IncludeDirectories = plan.IncludeDirectories.Union(user.IncludeDirectories, HostPlatform.PathComparer).ToArray(),
            Defines = plan.Defines.Union(user.Settings.Definitions, StringComparer.Ordinal).ToArray()
        };
    }

    // CMake 完成全部 add_subdirectory 后才能知道目标和已登记的源码。只在顶层排一次回调。
    internal static string CubeHook(GraphicalSourcesPlan user)
    {
        static string Paths(string[] paths) => string.Join("\n    ", paths.Select(p => "\"${CMAKE_SOURCE_DIR}/" + p + "\""));
        return $$"""
            if(CMAKE_CURRENT_SOURCE_DIR STREQUAL CMAKE_SOURCE_DIR)
              include_guard(GLOBAL)
              function(_studiox_user_sources)
                set(_sx_dirs "${CMAKE_SOURCE_DIR}")
                set(_sx_exes)
                while(_sx_dirs)
                  list(POP_FRONT _sx_dirs _sx_dir)
                  get_property(_sx_sub DIRECTORY "${_sx_dir}" PROPERTY SUBDIRECTORIES)
                  list(APPEND _sx_dirs ${_sx_sub})
                  get_property(_sx_targets DIRECTORY "${_sx_dir}" PROPERTY BUILDSYSTEM_TARGETS)
                  foreach(_sx_t IN LISTS _sx_targets)
                    get_property(_sx_type TARGET "${_sx_t}" PROPERTY TYPE)
                    if(_sx_type STREQUAL "EXECUTABLE")
                      list(APPEND _sx_exes "${_sx_t}")
                    endif()
                    if(_sx_type MATCHES "^(EXECUTABLE|OBJECT_LIBRARY|STATIC_LIBRARY|SHARED_LIBRARY)$")
                      get_property(_sx_files TARGET "${_sx_t}" PROPERTY SOURCES)
                      foreach(_sx_file IN LISTS _sx_files)
                        get_filename_component(_sx_path "${_sx_file}" ABSOLUTE BASE_DIR "${_sx_dir}")
                        if(WIN32)
                          string(TOLOWER "${_sx_path}" _sx_path)
                        endif()
                        set("_sx_known_${_sx_path}" 1)
                      endforeach()
                    endif()
                  endforeach()
                endwhile()
                set(_sx_app "{{user.Settings.Target}}")
                list(LENGTH _sx_exes _sx_count)
                if(_sx_app STREQUAL "" AND _sx_count EQUAL 1)
                  set(_sx_app "${_sx_exes}")
                endif()
                if(NOT _sx_app IN_LIST _sx_exes)
                  message(FATAL_ERROR "StudioX: select one executable target for user sources: ${_sx_exes}")
                endif()
                set(_sx_sources {{Paths(user.Sources)}})
                foreach(_sx_file IN LISTS _sx_sources)
                  set(_sx_key "${_sx_file}")
                  if(WIN32)
                    string(TOLOWER "${_sx_key}" _sx_key)
                  endif()
                  if(NOT DEFINED "_sx_known_${_sx_key}")
                    target_sources("${_sx_app}" PRIVATE "${_sx_file}")
                  endif()
                endforeach()
                target_include_directories("${_sx_app}" PRIVATE {{Paths(user.IncludeDirectories)}})
                target_compile_definitions("${_sx_app}" PRIVATE {{string.Join(" ", user.Settings.Definitions)}})
                message(STATUS "StudioX: user sources target ${_sx_app}")
              endfunction()
              cmake_language(DEFER CALL _studiox_user_sources)
            endif()
            """;
    }

    // 另一可执行程序也可能编译同名文件，仅看全局编译数据库无法证明它属于选中的固件。
    internal sealed class CubeVerification(string root, GraphicalSourcesPlan user)
    {
        private readonly Dictionary<string, (string[] Sources, string[] Dependencies)> targets = new(StringComparer.Ordinal);
        private string? selected;

        public void Observe(JsonElement target)
        {
            static IEnumerable<JsonElement> Items(JsonElement node, string name) =>
                node.TryGetProperty(name, out var array) ? array.EnumerateArray() : [];
            var id = target.GetProperty("id").GetString()!;
            targets.Add(id, (
                Items(target, "sources").Where(s => s.TryGetProperty("compileGroupIndex", out _))
                    .Select(s => s.GetProperty("path").GetString()!).ToArray(),
                Items(target, "dependencies").Select(d => d.GetProperty("id").GetString()!).ToArray()));
            if (target.GetProperty("type").GetString() != "EXECUTABLE" ||
                user.Settings.Target is { } requested && requested != target.GetProperty("name").GetString())
            {
                return;
            }
            if (selected != null)
            {
                throw new StudioXException("GRAPHICAL_SOURCES", "存在多个可执行目标，请指定用户源码的目标。");
            }
            selected = id;
            var groups = Items(target, "compileGroups").ToArray();
            var definitions = groups.SelectMany(g => Items(g, "defines"))
                .Select(x => x.GetProperty("define").GetString()!).ToHashSet(StringComparer.Ordinal);
            var includes = groups.SelectMany(g => Items(g, "includes"))
                .Select(x => Path.GetFullPath(x.GetProperty("path").GetString()!, root)).ToHashSet(HostPlatform.PathComparer);
            foreach (var macro in user.Settings.Definitions)
            {
                var name = macro.Split('=')[0];
                if (!definitions.Contains(macro) || definitions.Any(d => d != macro && d.Split('=')[0] == name))

                {
                    throw new StudioXException("GRAPHICAL_SOURCES", "用户宏未应用或与已有宏冲突：" + name);
                }
            }
            foreach (var directory in user.IncludeDirectories)

            {
                if (!includes.Contains(PathBoundary.Resolve(root, directory)))

                {
                    throw new StudioXException("GRAPHICAL_SOURCES", "用户头文件目录未进入目标：" + directory);
                }
            }
        }

        public void Check()
        {
            if (selected == null)
            {
                throw new StudioXException("GRAPHICAL_SOURCES", "找不到选定的可执行目标。");
            }
            var pending = new Stack<string>();
            pending.Push(selected);
            var sources = new HashSet<string>(HostPlatform.PathComparer);
            while (pending.TryPop(out var id))
            {
                if (!targets.Remove(id, out var target))
                {
                    continue;
                }
                foreach (var path in target.Sources)
                {
                    sources.Add(Path.GetFullPath(path, root));
                }
                foreach (var child in target.Dependencies)
                {
                    pending.Push(child);
                }
            }
            foreach (var path in user.Sources)

            {
                if (!sources.Contains(PathBoundary.Resolve(root, path)))

                {
                    throw new StudioXException("GRAPHICAL_SOURCES",
                                            "用户源码未进入选中目标或其依赖项，请检查目标和启用的 CMake 语言：" + path);
                }
            }
        }
    }

    // 自定义脚本可能覆盖工程钩子或没有开启 CXX/ASM。以生成的编译数据库核实，不让缺失输入静默通过。
    internal static async Task VerifyAsync(string root, GraphicalSourcesPlan user, bool vendor, CancellationToken token)
    {
        var expected = user.Sources.ToDictionary(path => PathBoundary.Resolve(root, path), _ => 0, HostPlatform.PathComparer);
        if (expected.Count == 0 && (!vendor || user.Settings.Definitions.Length == 0))
        {
            return;
        }
        var requested = user.Settings.Definitions.ToDictionary(d => d.Split('=')[0], StringComparer.Ordinal);
        var seenDefinitions = new HashSet<string>(StringComparer.Ordinal);
        await using var stream = File.OpenRead(PathBoundary.Resolve(root, ".build/compile_commands.json"));
        using var commands = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        foreach (var command in commands.RootElement.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var directory = command.GetProperty("directory").GetString()!;
            var source = Path.GetFullPath(command.GetProperty("file").GetString()!, directory);
            if (expected.ContainsKey(source))
            {
                expected[source]++;
            }
            if (!vendor || requested.Count == 0)
            {
                continue;
            }
            var arguments = command.TryGetProperty("arguments", out var list)
                ? list.EnumerateArray().Select(value => value.GetString()!).ToArray()
                : ProjectBuildSettings.SplitCommand(command.GetProperty("command").GetString()!);
            foreach (var arg in arguments.Where(arg => arg.StartsWith("-D", StringComparison.Ordinal)))
            {
                var definition = arg[2..];
                var name = definition.Split('=')[0];
                if (!requested.TryGetValue(name, out var macro))
                {
                    continue;
                }
                if (macro != definition)

                {
                    throw new StudioXException("GRAPHICAL_SOURCES", "编译参数存在同名宏冲突：" + name);
                }
                seenDefinitions.Add(definition);
            }
        }
        foreach (var (path, count) in expected)
        {
            if (count != 1)

            {
                throw new StudioXException("GRAPHICAL_SOURCES",
                                    $"用户源码 {Path.GetRelativePath(root, path)} 对应 {count} 条编译命令，请检查重复登记、目标和已开启的 CMake 语言。");
            }
        }
        if (vendor && requested.Count != seenDefinitions.Count)

        {
            throw new StudioXException("GRAPHICAL_SOURCES", "用户宏未进入编译命令，请核对 CMake 目标和配置脚本。");
        }
    }
}
