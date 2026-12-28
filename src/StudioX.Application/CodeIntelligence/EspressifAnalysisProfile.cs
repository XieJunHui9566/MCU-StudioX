namespace StudioX.Application.CodeIntelligence;

using System.Text.Json;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>把原生 SDK 参数转换成语言服务参数；转换结果不参与真实编译或 ABI 验证。</summary>
internal sealed record EspressifAnalysisProfile(string Target, string HeaderRoot, string[] Flags, string Description, ResolvedToolset Tools)
{
    private readonly CompilationResponseFiles responses = new();
    private readonly Dictionary<string, string> includePaths = new(StringComparer.Ordinal);
    internal string[] ResponsePaths => responses.Paths;
    internal bool InputsUnchanged(CancellationToken token)
    {
        foreach (var (absolute, normalized) in includePaths)
        {
            token.ThrowIfCancellationRequested();
            if (EspressifPathIdentity.NormalizePath(absolute).Replace('\\', '/') != normalized)
            {
                return false;
            }
        }
        return responses.Unchanged;
    }
    // 语言提示只需要入口元数据；跳过大型发行哈希表，完整校验仍由工具目录服务负责。
    private sealed record AnalysisTools(int FormatVersion, string Id, string Version, string Host, string CompilerId,
        Dictionary<string, string> Executables, string? Purpose, Dictionary<string, string>? ComponentVersions,
        Dictionary<string, string>? ResourceDirectories);
    public static bool IsXtensa(string target) => target is "esp32" or "esp32s3" or "esp8266";

    public static async Task<EspressifAnalysisProfile> ReadAsync(string runtime, string projectRoot,
        ProjectManifest project, CancellationToken token)
    {
        var settings = project.Espressif!;
        var root = PathBoundary.Resolve(runtime, $"toolsets/{project.ToolsetId}/{project.ToolsetVersion}");
        var metadata = await JsonStore.ReadAsync<AnalysisTools>(Path.Combine(root, "toolset.json"), token).ConfigureAwait(false);
        if (metadata.FormatVersion != 1 || metadata.Id != project.ToolsetId || metadata.Version != project.ToolsetVersion ||
            (metadata.ComponentVersions?.GetValueOrDefault(settings.Framework) ?? metadata.Version) != settings.SdkVersion ||
            metadata.CompilerId != project.CompilerId || metadata.Purpose != settings.Framework || metadata.Host != "win-x64" || metadata.Executables is null)
        {
            throw new StudioXException("LANGUAGE_ESPRESSIF_RUNTIME", "SDK 头文件与工程锁定的 Espressif 开发环境组件不一致。");
        }
        var manifest = new ToolsetManifest(metadata.FormatVersion, metadata.Id, metadata.Version, metadata.Host,
            metadata.CompilerId, metadata.Executables, [], ResourceDirectories: metadata.ResourceDirectories, Purpose: metadata.Purpose);
        // 这里只读取头文件，不执行 GCC 或 SDK 脚本；所有资源路径仍由开发环境组件边界约束。
        var tools = new ResolvedToolset(manifest, root, "").ForEspressifTarget(settings.Target);
        var compilerRoot = Path.GetDirectoryName(Path.GetDirectoryName(tools.Tool("gcc")))!;
        var targetTriple = settings.Target switch
        {
            "esp8266" => "xtensa-lx106-elf",
            "esp32" or "esp32s3" => "xtensa-esp-elf",
            _ => "riscv32-esp-elf"
        };
        var result = new List<string>
        {
            IsXtensa(settings.Target) ? "--target=i386-unknown-elf" : "--target=riscv32-unknown-elf",
            "-ffreestanding", "-ferror-limit=0",
            "-I" + Path.Combine(projectRoot, "main").Replace('\\', '/'),
            "-I" + Path.Combine(projectRoot, "src").Replace('\\', '/'),
            "-I" + Path.Combine(projectRoot, "include").Replace('\\', '/')
        };
        if (IsXtensa(settings.Target))
        {
            // LLVM clangd 没有 Xtensa 后端；这些标记只选择 SDK 声明分支，不代表验证了 Xtensa ABI。
            result.Add("-D__XTENSA__=1");
        }
        var configPath = PathBoundary.Resolve(projectRoot, ".build/config/sdkconfig.json");
        if (File.Exists(configPath))
        {
            using var config = JsonDocument.Parse(await File.ReadAllTextAsync(configPath, token).ConfigureAwait(false));
            if (config.RootElement.TryGetProperty("LIBC_PICOLIBC", out var library) && library.ValueKind == JsonValueKind.True)
            {
                // GCC specs 隐式加入 Picolibc；clangd 不执行 specs，须按实际生成配置恢复相同的头文件顺序。
                // 否则 Newlib 的 stdout 宏会遇到 Picolibc 的 sys/reent.h 兼容分支，产生误报。
                var picolibc = Path.Combine(compilerRoot, "picolibc", "include");
                if (!Directory.Exists(picolibc))
                {
                    throw new StudioXException("LANGUAGE_ESPRESSIF_LIBC", "工程已选择 Picolibc，但锁定的开发环境组件缺少对应头文件目录。");
                }
                result.AddRange(["-isystem", EspressifPathIdentity.NormalizePath(picolibc).Replace('\\', '/')]);
            }
        }
        var includes = Path.Combine(compilerRoot, targetTriple, "include");
        if (Directory.Exists(includes))
        {
            result.AddRange(["-isystem", EspressifPathIdentity.NormalizePath(includes).Replace('\\', '/')]);
        }
        var description = IsXtensa(settings.Target)
            ? "Xtensa 使用通用 32 位 C/C++ 解析；目标 ABI 以 SDK 编译为准"
            : "RISC-V 使用原生 SDK 参数进行 32 位 C/C++ 解析；编译结果以 SDK 为准";
        return new(settings.Target, EspressifPathIdentity.NormalizePath(root), result.ToArray(), description, tools);
    }

    public string[] Translate(string[] original, string directory, string file, string clangExecutable)
    {
        original = responses.Expand(original, directory);
        var translated = new List<string> { clangExecutable };
        for (var index = 1; index < original.Length; index++)
        {
            var argument = original[index];
            if (argument is "-D" or "-U" or "-x")
            {
                if (++index >= original.Length)
                {
                    throw new StudioXException("LANGUAGE_ESPRESSIF_COMMAND", "原生编译参数缺少值：" + argument);
                }
                translated.AddRange([argument, original[index]]);
            }
            else if (argument is "-I" or "-isystem" or "-iquote" or "-idirafter" or "-include" or "-imacros" or "-isysroot")
            {
                if (++index >= original.Length)
                {
                    throw new StudioXException("LANGUAGE_ESPRESSIF_COMMAND", "原生头文件参数缺少路径：" + argument);
                }
                translated.AddRange([argument, Normalize(original[index], directory)]);
            }
            else if (argument.StartsWith("-I", StringComparison.Ordinal) && argument.Length > 2)
            {
                translated.Add("-I" + Normalize(argument[2..], directory));
            }
            else if (argument.StartsWith("--sysroot=", StringComparison.Ordinal))
            {
                translated.Add("--sysroot=" + Normalize(argument[10..], directory));
            }
            else if (new[] { "-isystem", "-iquote", "-idirafter", "-include", "-imacros", "-isysroot" }
                .FirstOrDefault(prefix => argument.StartsWith(prefix, StringComparison.Ordinal) && argument.Length > prefix.Length) is { } includePrefix)
            {
                translated.AddRange([includePrefix, Normalize(argument[includePrefix.Length..], directory)]);
            }
            else if (argument.StartsWith("-D", StringComparison.Ordinal) || argument.StartsWith("-U", StringComparison.Ordinal) ||
                argument.StartsWith("-std=", StringComparison.Ordinal) ||
                argument is "-fexceptions" or "-fno-exceptions" or "-frtti" or "-fno-rtti" or "-funsigned-char" or "-fsigned-char" or
                    "-fshort-enums" or "-fshort-wchar" or "-nostdinc" or "-nostdinc++" or "-pthread")
            {
                translated.Add(argument);
            }
            else if (!IsXtensa(Target) && argument.StartsWith("-march=", StringComparison.Ordinal))
            {
                // Espressif 的厂商 ISA 扩展不在通用 LLVM 中；标准 ISA 仍按真实编译参数保留。
                translated.Add(string.Join('_', argument.Split('_').Where(part => !part.StartsWith('x'))));
            }
            else if (!IsXtensa(Target) && argument.StartsWith("-mabi=", StringComparison.Ordinal))
            {
                translated.Add(argument);
            }
        }
        // 链接、依赖文件、优化和 GCC 专用机器选项不能让 clangd 退出；原始数据库保持不变。
        translated.AddRange(Flags);
        translated.Add(file);
        return translated.ToArray();
    }

    private string Normalize(string value, string directory)
    {
        // 同一轮 SDK 加载中的翻译单元通常共用数十个 -I。以绝对路径区分不同工作目录的同名相对参数。
        var absolute = Path.GetFullPath(value, directory);
        if (includePaths.TryGetValue(absolute, out var saved))
        {
            return saved;
        }
        var normalized = EspressifPathIdentity.NormalizePath(absolute).Replace('\\', '/');
        if (includePaths.Count < 4096)
        {
            includePaths.Add(absolute, normalized);
        }
        return normalized;
    }
}
