namespace StudioX.Engine.Hdl;

using System.Security.Cryptography;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>预览、端口分析和原生映射共用同一离线执行路径。只发布调用方指定的产物。</summary>
public static class YosysRunner
{
    /// <summary>仅从已准备好的原生综合输入目录运行，返回映射产物与工具日志。</summary>
    public static async Task<ProcessResult> MapAsync(ResolvedToolset tools, ResolvedToolset pinTools,
        string directory, Ag32NativeBuildSettings settings, int includeCount,
        IProgress<string>? output = null, CancellationToken token = default, bool preserveRegisters = false)
    {
        var mapScript = await File.ReadAllTextAsync(Path.Combine(pinTools.ResourceDirectory("supra"), "etc/af_map.tcl"), token);
        mapScript = mapScript.Replace("__design_name__", "pins").Replace("__top_module__", "pins")
            .Replace("__lib_dirs__", "").Replace("__verilog_files__", "pins.v").Replace("__project_dir__", ".")
            .Replace("read_verilog -sv -overwrite", "read_verilog -sv -overwrite " +
                string.Join(" ", Enumerable.Range(0, includeCount).Select(index => "-Iincludes/" + index)) + " " +
                string.Join(" ", settings.Defines.Select(define => "-D" + define)));
        if (preserveRegisters)
        {
            // 厂商脚本除 RETIMING 开关外，在触发器映射后还有一次无条件的跨寄存器重定时。
            // 串行接口、互补输出及同步链有精确的拍边界，只对组合逻辑做 ABC 映射。
            mapScript = "set RETIMING false\n" +
                Regex.Replace(mapScript, @"(?m)^([ \t]*)abc -markgroups -dff -D 1[ \t]*\r?$", "$1abc -markgroups");
        }
        if (OperatingSystem.IsWindows())
        {
            // ABC 默认再次求系统临时目录的短名。改为当前容器工作目录，所有中间文件随私有副本回收。
            mapScript = "yosys scratchpad -set abc.nocleanup 1\n" + mapScript;
        }
        await File.WriteAllTextAsync(PathBoundary.Resolve(directory, "map.tcl"), mapScript, token);
        // 源文件在 Tcl 脚本执行前已被读入，原生单元选择必须在首次解析时可见。
        string[] arguments = ["-TQ", "-DSTUDIOX_AG32_NATIVE", "-L", "mapper.log", "-c", "map.tcl", "pins.v", .. settings.Sources.Select(file => "source/" + file)];
        return await RunAsync(new(tools.Tool("mapper"), arguments, directory, TimeSpan.FromMinutes(10),
            ToolsetEnvironment.Create(tools), Output: output, ContainProcessTree: true), directory, tools, null, "pins.vqm", "mapper.log", token);
    }

    internal static async Task<ProcessResult> RunAsync(ProcessRequest request, string snapshot,
        ResolvedToolset? tools, string? frontendDigest, string output, string? log, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
        {
            return await new ProcessRunner().RunAsync(request, token);
        }

        using var lease = ToolUsageLease.ForExecutable(request.Executable);
        using var work = new ToolWorkspace();
        var toolRoot = Directory.CreateDirectory(Path.Combine(work.DirectoryPath, "tool")).FullName;
        string executable;
        if (tools is null)
        {
            executable = Path.Combine(toolRoot, "yosys.exe");
            await CopyVerifiedAsync(request.Executable, executable, frontendDigest, token);
        }
        else
        {
            // 原生映射依赖相邻的 Tcl 库与数据目录，按已验证的组件清单保持相对布局。
            foreach (var (relative, hash) in tools.Manifest.Sha256)
            {
                token.ThrowIfCancellationRequested();
                var target = PathBoundary.Resolve(toolRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await CopyVerifiedAsync(PathBoundary.Resolve(tools.RootDirectory, relative), target, hash, token);
            }
            executable = PathBoundary.Resolve(toolRoot, tools.Manifest.Executables["mapper"]);
        }

        var run = Directory.CreateDirectory(Path.Combine(work.DirectoryPath, "run")).FullName;
        foreach (var file in ToolsetSnapshot.Capture(snapshot, token).Files)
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
        var result = await WindowsOfflineTool.RunAsync(work, isolated, token, useShortPaths: true);
        if (log is not null && File.Exists(PathBoundary.Resolve(run, log)))
        {
            File.Copy(PathBoundary.Resolve(run, log), PathBoundary.Resolve(snapshot, log));
        }
        if (result.Success)
        {
            token.ThrowIfCancellationRequested();
            var source = PathBoundary.Resolve(run, output);
            if (!File.Exists(source) || new FileInfo(source).Length == 0)
            {
                throw new StudioXException("HDL_SYNTHESIS", $"综合未生成 {output}。\n{result.StandardError}\n{result.StandardOutput}");
            }
            File.Copy(source, PathBoundary.Resolve(snapshot, output));
        }
        return result;
    }

    private static async Task CopyVerifiedAsync(string source, string destination, string? expected, CancellationToken token)
    {
        File.Copy(source, destination);
        await using var stream = File.OpenRead(destination);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
        if (!hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new StudioXException("HDL_TOOL_HASH", "综合工具副本与清单不一致：" + source);
        }
    }
}
