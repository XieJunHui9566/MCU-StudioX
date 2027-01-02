namespace StudioX.Engine;

using System.Text.Json;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>对 SDCC 的互斥内存模型做替换和生成后校验，避免多个开关的优先级改变 ABI。</summary>
internal static class SdccBuildOptions
{
    internal static string? Flag(SdccMemoryModel model) => model switch
    {
        SdccMemoryModel.ProjectDefault => null,
        SdccMemoryModel.Small => "--model-small",
        SdccMemoryModel.Medium => "--model-medium",
        SdccMemoryModel.Large => "--model-large",
        _ => throw new StudioXException("BUILD_SETTINGS", "不支持的 SDCC 内存模型。")
    };

    internal static string CMakeOverrides(ProjectBuildSettings settings)
    {
        var filters = new List<string>();
        if (settings.MemoryModel != SdccMemoryModel.ProjectDefault)
        {
            filters.Add("list(FILTER _studiox_options EXCLUDE REGEX \"^--model-(small|medium|large)$\")");
        }
        if (settings.IdataSizeBytes is not null)
        {
            filters.Add("list(FILTER _studiox_options EXCLUDE REGEX \"^SHELL:--iram-size [0-9]+$\")");
        }
        if (settings.XdataSizeBytes is not null || settings.Mon51Profile)
        {
            filters.Add("list(FILTER _studiox_options EXCLUDE REGEX \"^SHELL:--xram-size [0-9]+$\")");
        }
        return filters.Count == 0 ? "" : $$"""
        # project() 的注入早于器件子目录；延后到生成前移除包接口中已覆盖的模型或容量。
        # 用户在其他目标/全局/源文件中自定义的选项不静默删除，由真实命令校验拒绝冲突。
        function(_studiox_sdcc_replace_device_model)
            if(TARGET studiox_device)
                foreach(_studiox_property INTERFACE_COMPILE_OPTIONS INTERFACE_LINK_OPTIONS)
                    get_target_property(_studiox_options studiox_device ${_studiox_property})
                    if(_studiox_options)
                        {{string.Join('\n', filters)}}
                        set_property(TARGET studiox_device PROPERTY ${_studiox_property} "${_studiox_options}")
                    endif()
                endforeach()
            endif()
        endfunction()
        cmake_language(DEFER CALL _studiox_sdcc_replace_device_model)

        """;
    }

    internal static async Task VerifyCommandsAsync(string build, ProjectBuildSettings settings, StcRamLimits ram, ResolvedToolset tools,
        IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        var models = new HashSet<SdccMemoryModel>();
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(build, "compile_commands.json"), token));
        var sources = 0;
        foreach (var command in document.RootElement.EnumerateArray())
        {
            var file = command.GetProperty("file").GetString()!;
            if (!Path.GetExtension(file).Equals(".c", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var arguments = command.TryGetProperty("arguments", out var list)
                ? list.EnumerateArray().Select(value => value.GetString()!).ToArray()
                : SplitCommand(command.GetProperty("command").GetString()!);
            models.Add(ReadModel(arguments, settings.MemoryModel, file));
            sources++;
        }
        if (sources == 0 || models.Count != 1)
        {
            throw Conflict("工程的 C 编译单元必须使用同一 SDCC 内存模型。");
        }

        // Ninja 展开的是最终规则，覆盖自定义链接模板、全局 flags 与目标 link options。
        // 仅看 compile_commands 不能证明链接时选中了相同模型的 SDCC 运行库。
        ProcessResult result;
        try
        {
            result = await ReadCommandsAsync(build, tools, environment, token);
        }
        catch (Exception cause) when (cause is StudioXException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw new StudioXException((cause as StudioXException)?.Code ?? "SDCC_MEMORY_MODEL_COMMANDS",
                "无法安全读取 SDCC 的 Ninja 构建规则。" + cause.Message, cause);
        }
        await File.WriteAllTextAsync(Path.Combine(build, "studiox-sdcc-commands.txt"), result.StandardOutput + result.StandardError, token);
        if (!result.Success || result.OutputTruncated)
        {
            var reason = result.TimedOut ? "命令超时" : result.OutputTruncated ? "输出被截断" : $"退出码 {result.ExitCode}";
            throw new StudioXException("SDCC_MEMORY_MODEL_COMMANDS",
                $"无法完整核对 Ninja 的 SDCC 编译和链接命令（{reason}），请检查 studiox-sdcc-commands.txt。");
        }
        var compiler = tools.Tool("sdcc").Replace('\\', '/');
        var links = 0;
        var compiles = 0;
        foreach (var line in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Replace('\\', '/').Replace("\"", "").Contains(compiler, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            // Ninja 的 Windows 链接行外层包有 cmd /C 和嵌套引号；只解析已锁定编译器后的参数。
            var normalized = line.Replace('\\', '/');
            if (Regex.Matches(normalized, Regex.Escape(compiler), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Count != 1)
            {
                throw new StudioXException("SDCC_MEMORY_MODEL_COMMANDS", "自定义 Ninja 命令在同一行包含多次 SDCC 调用，无法唯一核对编译和链接设置。");
            }
            var argumentsText = normalized[(normalized.IndexOf(compiler, StringComparison.OrdinalIgnoreCase) + compiler.Length)..].TrimStart('"');
            var arguments = SplitCommand(Regex.Split(argumentsText, @"\s+&&\s+", RegexOptions.CultureInvariant)[0]);
            var model = ReadModel(arguments, settings.MemoryModel, "Ninja 最终命令");
            if (!models.Contains(model))
            {
                throw Conflict("SDCC 最终编译/链接命令的内存模型不一致。");
            }
            if (arguments.Contains("-c", StringComparer.Ordinal))
            {
                compiles++;
            }
            else
            {
                ram.VerifyLinkArguments(arguments, settings);
                links++;
            }
        }
        if (compiles == 0 || links != 1)
        {
            throw new StudioXException("SDCC_MEMORY_MODEL_COMMANDS", "未找到唯一的 SDCC 固件链接及对应编译命令；不接受无法核对模型的自定义构建规则。");
        }
    }

    private static async Task<ProcessResult> ReadCommandsAsync(string build, ResolvedToolset tools,
        IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        var ninja = tools.Tool("ninja");
        var timeout = TimeSpan.FromSeconds(30);
        if (!OperatingSystem.IsWindows())

        {
            return await new ProcessRunner().RunAsync(new(ninja, ["-C", build, "-t", "commands", "firmware.ihx"],
                            build, timeout, environment, RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
            {
                WriteDirectories = []
            }, token);
        }

        // -t commands 只解析规则，不需要正式构建使用的编译器、源码、管道及输出目录。
        using var lease = ToolUsageLease.ForExecutable(ninja);
        using var work = new ToolWorkspace();
        var program = await OfflineToolFiles.StageAsync(work, tools, ninja, token);
        var rules = Directory.CreateDirectory(Path.Combine(work.DirectoryPath, "rules")).FullName;
        var pending = new Queue<string>();
        var staged = new HashSet<string>(HostPlatform.PathComparer);
        pending.Enqueue("build.ninja");
        while (pending.TryDequeue(out var relative))
        {
            token.ThrowIfCancellationRequested();
            if (!staged.Add(relative))
            {
                continue;
            }
            var source = PathBoundary.Resolve(Path.GetDirectoryName(build)!, Path.GetFileName(build) + "/" + relative);
            if (!File.Exists(source))
            {
                continue;
            } // 由 Ninja 在原始规则行上诊断缺失的包含文件。
            var target = PathBoundary.Resolve(rules, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                WindowsFileIdentity.RequireSingleLink(input.SafeFileHandle, source);
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, true);
                await input.CopyToAsync(output, token);
            }
            // Ninja 的 include/subninja 相对于构建根目录，也允许非 .ninja 后缀。
            // 只追踪 CMake 输出的显式路径，不枚举其他构建产物，也不让工程变量指定宿主读取范围。
            await foreach (var line in File.ReadLinesAsync(target, token))
            {
                if (!line.StartsWith("include ", StringComparison.Ordinal) &&
                    !line.StartsWith("subninja ", StringComparison.Ordinal))
                {
                    continue;
                }
                var path = line[(line.IndexOf(' ') + 1)..].Trim();
                var name = Regex.Replace(path, @"\$(.?)", match => match.Groups[1].Value switch
                {
                    "$" or " " or ":" => match.Groups[1].Value,
                    _ => throw new StudioXException("SDCC_MEMORY_MODEL_COMMANDS",
                        $"无法在隔离环境核对 {relative} 的动态规则路径，请使用构建目录内的相对路径：{path}")
                }).Replace('\\', '/');
                var start = 0;
                while (name.AsSpan(start).StartsWith("./", StringComparison.Ordinal))
                {
                    start += 2;
                }
                pending.Enqueue(name[start..]);
            }
        }
        return await WindowsOfflineTool.RunAsync(work, new(program, ["-t", "commands", "firmware.ihx"], rules, timeout), token);
    }

    private static SdccMemoryModel ReadModel(string[] arguments, SdccMemoryModel selected, string source)
    {
        if (arguments.Any(argument => argument.StartsWith('@')))
        {
            throw new StudioXException("SDCC_MEMORY_MODEL_COMMANDS", "SDCC 内存模型无法从自定义响应文件命令中核对：" + source);
        }
        var flags = arguments.Where(argument => argument.StartsWith("--model", StringComparison.Ordinal)).ToArray();
        if (flags.Length > 1)
        {
            throw Conflict("SDCC 命令含多个互斥内存模型，请移除 CMake 自定义冲突选项：" + source);
        }
        var actual = flags.SingleOrDefault() switch
        {
            null => SdccMemoryModel.Small,
            "--model-small" => SdccMemoryModel.Small,
            "--model-medium" => SdccMemoryModel.Medium,
            "--model-large" => SdccMemoryModel.Large,
            _ => throw Conflict("STC 8 位工程只支持 small、medium、large 内存模型：" + source)
        };
        if (selected != SdccMemoryModel.ProjectDefault && (flags.Length != 1 || actual != selected))
        {
            throw Conflict("SDCC 命令未应用所选内存模型，请检查自定义 CMake 规则：" + source);
        }
        return actual;
    }

    private static StudioXException Conflict(string message) => new("SDCC_MEMORY_MODEL_CONFLICT", message);
    private static string[] SplitCommand(string command) => Regex.Matches(command, "(?:[^\\s\"']+|\"[^\"]*\"|'[^']*')+")
        .Select(match => match.Value.Trim('"', '\'')).ToArray();
}
