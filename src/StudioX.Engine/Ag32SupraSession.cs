namespace StudioX.Engine;

using System.Runtime.Versioning;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

/// <summary>同一次布局搜索共用只读 Supra 和许可，每个种子独立生成网表、报告和位流。</summary>
internal sealed class Ag32SupraSession(ToolWorkspace workspace, ResolvedToolset tools, string home) : IDisposable
{
    public void Dispose() => workspace.Dispose();

    internal async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken token, bool native = false,
        string? macro = null)
    {
        // Supra 将 ALTA_HOME 写入 Tcl source 表达式，Windows 反斜杠会变成转义字符。
        var environment = OperatingSystem.IsWindows() ? new Dictionary<string, string>() : ToolsetEnvironment.Create(tools);
        environment["ALTA_HOME"] = home.Replace('\\', '/');
        request = request with
        {
            Environment = environment
        };
        if (!OperatingSystem.IsWindows())

        {
            return await new ProcessRunner().RunAsync(request with
            {
                WriteDirectories = [request.WorkingDirectory, home],
                RemoveEnvironment = ToolsetEnvironment.AmbientVariables.Concat(["ALTA_HOME", "YOSYS_DATDIR", "YOSYS_ABC_EXECUTABLE"]).ToArray()
            }, token);
        }

        var source = request.WorkingDirectory;
        var relative = "run/" + Guid.NewGuid().ToString("N");
        var run = Directory.CreateDirectory(PathBoundary.Resolve(workspace.DirectoryPath, relative)).FullName;
        string[] inputs = native ? ["route.tcl", "pins.vqm"] : ["pins.vx", "pins.hx"];
        foreach (var name in inputs.Concat(["pins.vex", "studiox-clocks.sdc", "studiox-gpio.asf"]))

        {
            await CopyAsync(PathBoundary.Resolve(source, name), PathBoundary.Resolve(run, name), token);
        }
        if (macro is not null)

        {
            foreach (var name in new[] { macro, Path.ChangeExtension(macro, ".asf") })

            {
                await CopyAsync(PathBoundary.Resolve(source, name), PathBoundary.Resolve(run, name), token);
            }
        }

        var arguments = request.Arguments.ToArray();
        if (!native)
        {
            using var lease = ToolUsageLease.ForExecutable(request.Executable);
            arguments[^1] = await OfflineToolFiles.StageFileAsync(workspace, tools, arguments[^1], token);
        }
        var program = PathBoundary.Resolve(workspace.DirectoryPath, Path.GetRelativePath(tools.RootDirectory, request.Executable).Replace('\\', '/'));
        var result = await WindowsOfflineTool.RunAsync(workspace, request with
        {
            Executable = program,
            Arguments = arguments,
            WorkingDirectory = run
        }, token);

        // 进程树已退出。只接受当前种子生成的指定文件，失败时仍保留厂商日志。
        run = PathBoundary.Resolve(workspace.DirectoryPath, relative);
        var files = ToolsetSnapshot.Capture(run, token);
        var log = native ? "supra.log" : "logic_log.txt";
        if (files.ContainsFile(log))
        {
            await PublishAsync(log);
        }
        if (!result.Success)
        {
            return result;
        }
        string[] required = native
            ? ["pins.bin", "pins_routed.v", "fmax.rpt", .. Ag32NativeTiming.ReportFiles]
            : ["pins.bin", "pins_routed.v", log, "logic_db/io.asf", "logic_db/coverage.rpt.gz",
                "logic_db/setup_summary.rpt.gz", "logic_db/hold_summary.rpt.gz"];
        foreach (var name in required)

        {
            if (!files.ContainsFile(name))

            {
                return result with
                {
                    ExitCode = 1,
                    StandardError = result.StandardError + "\nSupra 缺少本次布局产物：" + name
                };
            }
        }
        foreach (var name in files.Files)
        {
            if (name == log || name == "pins.bin")
            {
                continue;
            }
            if (required.Contains(name) || IsDiagnostic(name, native))

            {
                await PublishAsync(name);
            }
        }
        await PublishAsync("pins.bin");
        return result;

        async Task PublishAsync(string name)
        {
            // 可能跨卷。禁止沿用容器写入权限，也不写穿构建区已有的文件链接。
            var destination = PathBoundary.Resolve(source, name);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var pending = destination + "." + Guid.NewGuid().ToString("N");
            try
            {
                await CopyAsync(PathBoundary.Resolve(run, name), pending, token);
                File.Move(pending, destination, overwrite: true);
            }
            finally
            {
                File.Delete(pending);
            }
        }
    }

    // 只导出厂商生成的布局诊断文件。Tcl 写入的其他文件和子目录不进入工程。
    private static bool IsDiagnostic(string relative, bool native)
    {
        if (!native && relative == "pins.inc" || native && Ag32ConstraintGuard.Reports.Contains(relative))

        {
            return true;
        }
        var database = native ? "alta_db/" : "logic_db/";
        return relative.StartsWith(database, StringComparison.Ordinal) && relative[database.Length..] is
            "alta_lib.v" or "alta.apf" or "alta.asf" or "alta.cellmap" or "alta.pinmap" or "alta.sdc" or "alta.termmap" or
            "alta0.apf" or "alta0.aqf" or "alta0.asf" or "attr0.asf" or "io.asf" or "filtered.vx" or "flatten.vx" or
            "packed.vx" or "pack.tx" or "place.tx" or "route.tx" or "fmax.rpt" or "hold.rpt.gz" or "setup.rpt.gz" or "xfer.rpt";
    }

    [SupportedOSPlatform("windows")]
    private static async Task CopyAsync(string source, string destination, CancellationToken token)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1, true);
        WindowsFileIdentity.RequireSingleLink(input.SafeFileHandle, source);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, true);
        await input.CopyToAsync(output, token);
    }
}
