namespace StudioX.Engine;

using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;
using static VendorMdkProject;

/// <summary>只消费 Work Bench 标准 CMake 模板的源码清单、Debug 宏和 GCC 目标字段。</summary>
internal static class VendorAtCMake
{
    internal static async Task<VendorBuildPlan> ReadAsync(string root, VendorProjectInspection inspection, CancellationToken token)
    {
        var top = await Read("CMakeLists.txt");
        var generated = await Read("cmake/at32_workbench/CMakeLists.txt");
        var toolchain = await Read("cmake/gcc-arm-none-eabi.cmake");
        if (!top.Contains("add_subdirectory(cmake/at32_workbench)", StringComparison.Ordinal) ||
            !top.Contains("include(\"cmake/gcc-arm-none-eabi.cmake\")", StringComparison.Ordinal) ||
            !top.Contains("set(CMAKE_C_STANDARD 11)", StringComparison.Ordinal) ||
            !toolchain.Contains("set(CMAKE_C_FLAGS_DEBUG \"-O0 -g3\")", StringComparison.Ordinal))

        {
            throw Unsupported("请使用 AT32 Work Bench 的标准 GCC CMake 模板，当前仅能映射其 Debug 配置。");
        }

        // 只允许固定清单及模板预留的字面量输入，不解释条件、脚本、外部库或动态文件搜索。
        var declarations = Regex.Matches(generated, @"(?m)^set\(\s*(\w+)\s", RegexOptions.NonBacktracking);
        if (declarations.Count != 6 || List("WK_LINK_DIRS").Length != 0 || List("WK_LINK_LIBS") is not ["AT32_Drivers"] ||
            Extra("target_link_directories").Length != 0 || Extra("target_link_libraries", false) is not ["at32_workbench"])

        {
            throw Unsupported("AT32 CMake 目标包含自定义库或中间件，请导出标准单目标 C 工程。");
        }
        var defines = List("WK_Defines_Syms").Concat(Extra("target_compile_definitions"))
            .Select(value => value == "$<$<CONFIG:Debug>:DEBUG>" ? "DEBUG" : value).ToArray();
        var includes = List("WK_Include_Dirs").Concat(Extra("target_include_directories")).Select(ProjectPath).ToArray();
        var sources = List("WK_Application_Src").Concat(List("AT32_Drivers_Src")).Concat(Extra("target_sources"))
            .Select(ProjectPath).ToArray();
        var flags = Single(toolchain, @"(?m)^set\(TARGET_FLAGS\s+""([^""]+)""\)").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        ValidateAtFlags(flags);
        var cpu = flags.Single(flag => flag.StartsWith("-mcpu=", StringComparison.Ordinal));
        var startup = sources.Where(file => Path.GetExtension(file) is ".s" or ".S").ToArray();
        if (startup.Length != 1 || !await IsGccStartupAsync(root, startup[0], cpu, token))

        {
            throw Unsupported("请核对 AT32 CMake 的唯一 GCC 启动文件及处理器。");
        }
        CheckTarget(inspection.DeclaredDevice, startup[0], defines);
        var linker = ProjectPath(Single(toolchain.Replace("\\\"", "\"", StringComparison.Ordinal),
            @"(?m)^set\(CMAKE_C_LINK_FLAGS\s+""\$\{CMAKE_C_LINK_FLAGS\}\s+-T\s+""([^""]+\.ld)""""\)"));
        var memory = VendorBuildInputs.ReadMemory(root, linker);
        return new(Entry(sources), linker, sources, includes, defines, [.. flags.Union(["-mthumb"])],
            memory.FlashOrigin, memory.FlashBytes, memory.RamOrigin, memory.RamBytes);

        string ProjectPath(string value)
        {
            const string prefix = "${CMAKE_SOURCE_DIR}/";
            return Resolve(root, "", value.StartsWith(prefix, StringComparison.Ordinal) ? value[prefix.Length..] : value);
        }

        string[] List(string name) => Tokens(Single(generated, $@"(?m)^set\(\s*{name}\s+([^()]*)\)"));

        string[] Extra(string name, bool isPrivate = true) => Tokens(Single(top,
            @"(?m)^" + name + @"\(\s*\$\{CMAKE_PROJECT_NAME\}\s+" + (isPrivate ? "PRIVATE" : "") + @"([^()]*)\)"));

        async Task<string> Read(string file)
        {
            var full = PathBoundary.Resolve(root, file);
            if (!File.Exists(full))
            {
                throw Unsupported("缺少 AT32 CMake 构建描述 " + file);
            }
            var bytes = await BoundedFile.ReadAllBytesAsync(full, 2 * 1024 * 1024, "VENDOR_FILE", token);
            var text = Regex.Replace(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'), @"(?m)^[ \t]*#.*$", "");
            if (Regex.IsMatch(text, @"(?im)^[ \t]*(?:file|list|string|execute_process|add_custom_\w+|add_compile_\w+|target_compile_options|target_link_options|add_definitions|include_directories|link_libraries|foreach|function|macro)\s*\(") ||
                Regex.Matches(text, @"(?im)^[ \t]*include\s*\(").Count != (file == "CMakeLists.txt" ? 1 : 0) ||
                Regex.Matches(text, @"(?im)^[ \t]*add_subdirectory\s*\(").Count != (file == "CMakeLists.txt" ? 1 : 0) ||
                Regex.Matches(text, @"(?im)^[ \t]*set\s*\(\s*CMAKE_(?:C_FLAGS|ASM_FLAGS|C_LINK_FLAGS)(?:_DEBUG)?\s").Count !=
                    (file.EndsWith(".cmake", StringComparison.OrdinalIgnoreCase) ? 10 : 0))

            {
                throw Unsupported($"{file} 含动态输入或附加命令，无法按标准模板导入。");
            }
            return text;
        }
    }

    private static string Single(string text, string pattern)
    {
        var matches = Regex.Matches(text, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return matches.Count == 1 ? matches[0].Groups[1].Value : throw Unsupported("AT32 CMake 模板字段缺失或重复，无法确认构建输入。");
    }

    private static string[] Tokens(string text)
    {
        // 允许带空格的已引用路径；不把变量表达式或未闭合的引号拼接成文件名。
        var tokens = new List<string>();
        var offset = 0;
        foreach (Match match in Regex.Matches(text, @"\G\s*(?:""([^""]+)""|([^\s""]+))(?=\s|$)", RegexOptions.None, TimeSpan.FromSeconds(1)))
        {
            tokens.Add(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value);
            offset = match.Index + match.Length;
        }
        if (!text.AsSpan(offset).IsWhiteSpace())
        {
            throw Unsupported("AT32 CMake 清单含不支持的路径或引号。");
        }
        return [.. tokens];
    }
}
