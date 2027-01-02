namespace StudioX.Engine.Hdl;

using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>预览、端口分析和原生映射共用同一离线执行路径。只发布调用方指定的产物。</summary>
public static class YosysRunner
{
    internal static readonly string[] CounterResources = ["Counter.tcl", "CounterNormalize.v", "Counter.v"];
    internal static readonly string[] LogicResources = ["Logic.v", "Selector.v"];
    /// <summary>仅从已准备好的原生综合输入目录运行，返回映射产物与工具日志。</summary>
    public static async Task<ProcessResult> MapAsync(ResolvedToolset tools, ResolvedToolset pinTools,
        string directory, Ag32NativeBuildSettings settings, int includeCount,
        IProgress<string>? output = null, CancellationToken token = default, bool preserveRegisters = false,
        bool splitIncrements = false, bool lookAhead = false, bool optimizeLogic = false)
    {
        var mapScript = await File.ReadAllTextAsync(Path.Combine(pinTools.ResourceDirectory("supra"), "etc/af_map.tcl"), token);
        mapScript = mapScript.Replace("__design_name__", "pins").Replace("__top_module__", "pins")
            .Replace("__lib_dirs__", "").Replace("__verilog_files__", "pins.v").Replace("__project_dir__", ".")
            .Replace("read_verilog -sv -overwrite", "read_verilog -sv -overwrite " +
                string.Join(" ", Enumerable.Range(0, includeCount).Select(index => "-Iincludes/" + index)) + " " +
                string.Join(" ", settings.Defines.Select(define => "-D" + define)));
        // 布线报告只列出最慢的一段进位，不能由该段长度推断运算位宽。
        // 在算术合并前观察 wreduce 保留的输出宽度；初次综合不修改电路。
        const string anchor = @"(?m)^[ \t]*alumacc[ \t]*\r?$";
        if (!splitIncrements && !optimizeLogic && !preserveRegisters && Regex.Count(mapScript, anchor) == 1)
        {
            mapScript = Regex.Replace(mapScript, anchor, _ => """
                    if {[string length [yosys tee -q -s result.string select -list {t:$add} r:Y_WIDTH>=24 %i r:Y_WIDTH<=64 %i]]} {
                        yosys log SX_WIDE_ADD
                    }
                    alumacc
                """);
        }
        if (splitIncrements || optimizeLogic)
        {
            // 在厂商合并算术单元之前变换 RTLIL。让短段的进位选择留在数据端，避免转成长扇出的 CLK_EN。
            if (Regex.Count(mapScript, anchor) != 1)

            {
                throw new StudioXException("AG32_LOGIC_MAP", "当前原生综合脚本缺少唯一的算术映射入口。");
            }
            async Task CopyMapAsync(string name, string file)
            {
                using var resource = typeof(YosysRunner).Assembly.GetManifestResourceStream("StudioX.Ag32." + name)!;
                using var reader = new StreamReader(resource);
                await File.WriteAllTextAsync(PathBoundary.Resolve(directory, file), await reader.ReadToEndAsync(token), token);
            }
            var passes = "";
            if (splitIncrements)
            {
                await CopyMapAsync("Increment.v", "increment.v");
                // 在分解判等之前，先匹配完整计数反馈环。
                if (lookAhead)
                {
                    foreach (var file in CounterResources)
                    {
                        await CopyMapAsync(file, file);
                    }
                    passes += "    source Counter.tcl\n    opt -fast\n";
                }
                passes += "    techmap -map increment.v\n    opt -fast\n";
                mapScript = "set MINCE 17\n" + mapScript;
            }
            if (optimizeLogic)
            {
                // 带约束的工程只允许等宽加一的组合分段，不插入前瞻状态或改变厂商寄存器使能策略。
                if (preserveRegisters && !splitIncrements)
                {
                    await CopyMapAsync("Increment.v", "increment.v");
                    passes += """
                            if {[string length [yosys tee -q -s result.string select -list {t:$add} r:Y_WIDTH>=24 %i r:Y_WIDTH<=64 %i]]} {
                                techmap -map increment.v * a:keep %d
                                opt -fast
                            }
                        """ + "\n";
                }
                // muxpack 只合并能证明选择条件互斥的链。保留其它优先级与既有的 keep 单元。
                foreach (var file in LogicResources)
                {
                    await CopyMapAsync(file, file);
                }
                // 宽归约树适合较少重写的 LUT 映射。含算术、关系比较或动态移位时保留厂商 ABC 策略。
                const string lut = @"(?m)^[ \t]*abc -lut 4[ \t]*\r?$";
                if (!splitIncrements && Regex.Count(mapScript, lut) == 1)
                {
                    passes += """
                            set sx_tree [expr {
                                [string length [yosys tee -q -s result.string select -list {t:$reduce_*} {t:$eq} %u {t:$ne} %u r:A_WIDTH>=16 %i]] &&
                                ![string length [yosys tee -q -s result.string select -list {t:$add} {t:$sub} {t:$mul} {t:$lt} {t:$le} {t:$gt} {t:$ge} {t:$*sh*} {t:$bmux}]]
                            }]
                        """ + "\n";
                    mapScript = Regex.Replace(mapScript, lut, _ =>
                        "    if {$sx_tree} {\n        yosys log SX_LUT_TREE\n        abc -lut 4 -fast\n    } else {\n        abc -lut 4\n    }");
                }
                passes += "    muxpack\n    techmap -autoproc -map Logic.v -map Selector.v * a:keep %d\n    opt -fast\n";
            }
            mapScript = Regex.Replace(mapScript, anchor, _ => passes + "    alumacc");
        }
        if (preserveRegisters)
        {
            // 厂商脚本除 RETIMING 开关外，在触发器映射后还有一次无条件的跨寄存器重定时。
            // 串行接口、互补输出及同步链有精确的拍边界，只对组合逻辑做 ABC 映射。
            mapScript = "set RETIMING false\n" +
                Regex.Replace(mapScript, @"(?m)^([ \t]*)abc -markgroups -dff -D 1[ \t]*\r?$", "$1abc -markgroups");
        }
        if (OperatingSystem.IsWindows())
        {
            // Windows 隔离进程中 Tcl 的 stdout 可能失效。只移除两处日期横幅，保留所有综合诊断。
            mapScript = mapScript.Replace("""puts [clock format [clock seconds] -format "%a %b %d %T %Y"]""", "", StringComparison.Ordinal);
            // ABC 默认再次求系统临时目录的短名。改为当前容器工作目录，所有中间文件随私有副本回收。
            mapScript = "yosys scratchpad -set abc.nocleanup 1\n" + mapScript;
        }
        await File.WriteAllTextAsync(PathBoundary.Resolve(directory, "map.tcl"), mapScript, token);
        // 源文件在 Tcl 脚本执行前已被读入，原生单元选择必须在首次解析时可见。
        string[] arguments = ["-TQ", "-DSTUDIOX_AG32_NATIVE", "-L", "mapper.log", "-c", "map.tcl", "pins.v", .. settings.Sources.Select(file => "source/" + file)];
        return await RunAsync(new(tools.Tool("mapper"), arguments, directory, TimeSpan.FromMinutes(10),
            ToolsetEnvironment.Create(tools), Output: output, ContainProcessTree: true), directory, tools, null, "pins.vqm", "mapper.log", token,
            nativeMap: true);
    }

    internal static async Task<ProcessResult> RunAsync(ProcessRequest request, string snapshot,
        ResolvedToolset? tools, string? frontendDigest, string output, string? log, CancellationToken token, bool nativeMap = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            return await new ProcessRunner().RunAsync(request, token);
        }

        using var lease = ToolUsageLease.ForExecutable(request.Executable);
        using var work = new ToolWorkspace();
        using var component = await YosysComponent.OpenAsync(tools, request.Executable, token);
        var toolRoot = component?.DirectoryPath ?? Directory.CreateDirectory(Path.Combine(work.DirectoryPath, "tool")).FullName;
        string executable;
        if (component is not null)
        {
            executable = request.Executable;
        }
        else if (tools is null)
        {
            executable = Path.Combine(toolRoot, "yosys.exe");
            await YosysStaging.CopyVerifiedAsync(request.Executable, executable, frontendDigest, token);
        }
        else
        {
            // 原生映射依赖相邻的 Tcl 库与数据目录，按已验证的组件清单保持相对布局。
            foreach (var (relative, hash) in tools.Manifest.Sha256)
            {
                token.ThrowIfCancellationRequested();
                var target = PathBoundary.Resolve(toolRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await YosysStaging.CopyVerifiedAsync(PathBoundary.Resolve(tools.RootDirectory, relative), target, hash, token);
            }
            executable = PathBoundary.Resolve(toolRoot, tools.Manifest.Executables["mapper"]);
        }

        var run = Directory.CreateDirectory(Path.Combine(work.DirectoryPath, "run")).FullName;
        var inputs = nativeMap ? YosysStaging.MappingInputs(snapshot, token) : ToolsetSnapshot.Capture(snapshot, token).Files;
        foreach (var file in inputs)
        {
            token.ThrowIfCancellationRequested();
            var target = PathBoundary.Resolve(run, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(PathBoundary.Resolve(snapshot, file), target);
        }
        var relativeDirectory = Path.GetRelativePath(snapshot, request.WorkingDirectory).Replace('\\', '/');
        var cwd = relativeDirectory == "." ? run : PathBoundary.Resolve(run, relativeDirectory);
        var isolated = request with
        {
            Executable = executable,
            WorkingDirectory = cwd,
            Environment = null
        };
        var result = await WindowsOfflineTool.RunStagedAsync(work, isolated, token, useShortPaths: true,
            verifiedComponent: component?.DirectoryPath);
        if (log is not null)
        {
            await YosysStaging.CopyOutputAsync(work, snapshot, log, required: false, token);
        }
        if (result.Success)
        {
            token.ThrowIfCancellationRequested();
            if (!await YosysStaging.CopyOutputAsync(work, snapshot, output, required: true, token))
            {
                throw new StudioXException("HDL_SYNTHESIS", $"综合未生成 {output}。\n{result.StandardError}\n{result.StandardOutput}");
            }
        }
        return result;
    }
}
