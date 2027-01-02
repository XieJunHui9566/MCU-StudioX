namespace StudioX.Engine;

using System.Text.Json;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>只对声明式 IDF 工程省略重新配置。任何未识别的脚本仍由原生 SDK 构建。</summary>
internal static class EspressifReuseInputs
{
    internal static async Task<bool> EligibleAsync(string stage, string tools, CancellationToken token)
    {
        var build = PathBoundary.Resolve(stage, ".build");
        foreach (var relative in new[] { "build.ninja", "CMakeCache.txt", "CMakeFiles/rules.ninja",
            "studiox-idf-runtime.json", "compile_commands.json", "project_description.json", "flasher_args.json" })

        {
            if (!File.Exists(PathBoundary.Resolve(build, relative)))
            {
                return false;
            }
        }

        var reply = PathBoundary.Resolve(build, ".cmake/api/v1/reply");
        var index = new DirectoryInfo(reply).EnumerateFiles("index-*.json").MaxBy(file => file.LastWriteTimeUtc);
        if (index is null)
        {
            return false;
        }
        using var response = await ReadAsync(index.Name);
        var answer = response.RootElement.GetProperty("reply").GetProperty("client-studiox").GetProperty("cmakeFiles-v1");
        using var inputs = await ReadAsync(answer.GetProperty("jsonFile").GetString()!);
        var scripts = new HashSet<string>(HostPlatform.PathComparer) { "CMakeLists.txt" };
        var toolRoots = new[] { tools, EspressifNativePath.For(tools) };
        var stageRoots = new[] { stage, EspressifNativePath.For(stage) };
        foreach (var item in inputs.RootElement.GetProperty("inputs").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(item.GetProperty("path").GetString()!, stage);
            if (toolRoots.Any(owner => Within(owner, path)))
            {
                continue;
            }
            var owner = stageRoots.FirstOrDefault(directory => Within(directory, path));
            if (owner is null)
            {
                return false;
            }
            var relative = Path.GetRelativePath(owner, path).Replace(Path.DirectorySeparatorChar, '/');
            // 生成的配置、工具链适配和整张依赖图已由私有目录指纹覆盖。
            if (relative.StartsWith(".build/", HostPlatform.PathComparison))
            {
                continue;
            }
            if (Path.GetFileName(relative).Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".cmake", StringComparison.OrdinalIgnoreCase))
            {
                scripts.Add(relative);
            }
        }
        // IDF 还会在子 CMake 进程里扫描组件；这些输入不一定全部列入主配置的 File API。
        foreach (var file in ProjectSourceSnapshot.Files(stage, token: token))

        {
            if (Path.GetFileName(file).Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) ||
                            Path.GetFileName(file).Equals("project_include.cmake", StringComparison.OrdinalIgnoreCase))

            {
                scripts.Add(file);
            }
        }
        foreach (var script in scripts)
        {
            var file = PathBoundary.Resolve(stage, script);
            if (new FileInfo(file).Length > 512 * 1024 ||
                !Declarative(await File.ReadAllTextAsync(file, token), script.Contains('/')))

            {
                return false;
            }
        }
        return true;

        static bool Within(string owner, string path) => path.StartsWith(owner + Path.DirectorySeparatorChar, HostPlatform.PathComparison);
        async Task<JsonDocument> ReadAsync(string name) => JsonDocument.Parse(await BoundedFile.ReadAllBytesAsync(
            PathBoundary.Resolve(reply, name), 8 * 1024 * 1024, "ESPRESSIF_CACHE", token));
    }

    // 只接受无嵌套调用的声明。文件读写、环境探测、任意 include、动态调用及自定义目标均回退。
    internal static bool Declarative(string script, bool component = false)
    {
        var variables = new HashSet<string>(StringComparer.Ordinal);
        var rest = script.AsSpan().TrimStart();
        while (!rest.IsEmpty)
        {
            if (rest[0] == '#')
            {
                if (rest.StartsWith("#[", StringComparison.Ordinal))
                {
                    return false;
                }
                var newline = rest.IndexOf('\n');
                if (newline < 0)
                {
                    return true;
                }
                rest = rest[(newline + 1)..].TrimStart();
                continue;
            }
            var open = rest.IndexOf('(');
            var close = rest.IndexOf(')');
            if (open <= 0 || close <= open)
            {
                return false;
            }
            var command = rest[..open].TrimEnd().ToString().ToLowerInvariant();
            var args = rest[(open + 1)..close].Trim().ToString();
            rest = rest[(close + 1)..].TrimStart();
            switch (command)
            {
                case "include" when args.Trim('"') == "$ENV{IDF_PATH}/tools/cmake/project.cmake":
                case "idf_build_set_property" when args == "MINIMAL_BUILD ON":
                case "set" when Safe(args, "^IDF_TARGET \"[a-z0-9_]+\" CACHE STRING \"StudioX locked SDK target\"$"):
                case "set" when Safe(args, "^EXTRA_COMPONENT_DIRS \"[$][{]CMAKE_CURRENT_LIST_DIR[}]/[a-zA-Z0-9_-]+\"$"):
                case "set" when Safe(args, @"^COMPONENTS(\s+[a-zA-Z0-9_-]+)+$"):
                case "cmake_minimum_required" when Safe(args, @"^VERSION\s+[0-9.]+$"):
                case "project" when Safe(args, @"^[\w.-]+$"):
                case "if" when Safe(args, "^\"?[$][{]IDF_VERSION_MAJOR[}][.][$][{]IDF_VERSION_MINOR[}]\"?\\s+VERSION_[A-Z_]+\\s+\"?[0-9.]+\"?$"):
                case "else" or "endif" when args.Length == 0:
                    continue;
                case "set" or "list":
                    if (command == "list")
                    {
                        if (!args.StartsWith("APPEND ", StringComparison.Ordinal))
                        {
                            return false;
                        }
                        args = args[7..].TrimStart();
                    }
                    if (!Safe(args, "^[a-z_][a-z0-9_]*([\\s]+\"?[a-zA-Z0-9_.-]+\"?)+$"))
                    {
                        return false;
                    }
                    variables.Add(args.Split((char[]?)null, 2)[0]);
                    break;
                case "idf_component_register":
                    // 标准模板在 src/ 注册父目录下的 include。根脚本不允许向上查找。
                    if (component)
                    {
                        args = args.Replace("\"../include\"", "\"include\"", StringComparison.Ordinal);
                    }
                    foreach (var variable in variables)

                    {
                        args = args.Replace("$" + "{" + variable + "}", "local", StringComparison.Ordinal);
                    }
                    if (!Safe(args, "^[\\w\\s./\"+-]*$") || args.Contains("..", StringComparison.Ordinal) ||
                        Safe(args, "(^|[\\s\"])/"))
                    {
                        return false;
                    }
                    break;
                default:
                    return false;
            }
        }
        return true;

        static bool Safe(string text, string pattern) => Regex.IsMatch(text, pattern,
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }
}
