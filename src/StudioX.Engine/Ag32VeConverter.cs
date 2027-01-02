namespace StudioX.Engine;

using System.Runtime.Versioning;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

/// <summary>引脚查询和 VE 转换共用一条离线入口。Supra 的许可目录和工程根目录不进入容器。</summary>
internal static class Ag32VeConverter
{
    internal static async Task<ProcessResult> RunAsync(ResolvedToolset tools, string target, string directory,
        CancellationToken token, string[]? macroArguments = null, IProgress<string>? output = null, bool native = false)
    {
        var netlist = native ? "pins.v" : "pins.vx";
        var timeout = macroArguments is null ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(native ? 10 : 2);
        string[] Arguments(string script) => macroArguments is null
            ? ["-I", "-B", "-X", "utf8", script, "-d", target, "-p", "-f"]
            : ["-I", "-B", .. native ? Array.Empty<string>() : ["-X", "utf8"], script, "-d", target,
                .. macroArguments, "-c", "pins.hx", "pins.ve", netlist, "-x", "pins.vex"];

        var python = tools.Tool("python");
        var converter = tools.Tool("converter");
        if (!OperatingSystem.IsWindows())
        {
            string[] remove = native ? ["ALTA_HOME", "YOSYS_DATDIR", "YOSYS_ABC_EXECUTABLE"] : ["ALTA_HOME"];
            return await new ProcessRunner().RunAsync(new(python, Arguments(converter), directory, timeout,
                ToolsetEnvironment.Create(tools), RemoveEnvironment: ToolsetEnvironment.AmbientVariables.Concat(remove).ToArray(),
                Output: output)
            {
                WriteDirectories = macroArguments is null ? [] : [directory]
            }, token);
        }

        using var lease = ToolUsageLease.ForExecutable(python);
        using var work = new ToolWorkspace();
        var program = await OfflineToolFiles.StageAsync(work, tools, python, token);
        var script = await OfflineToolFiles.StageFileAsync(work, tools, converter, token);
        await OfflineToolFiles.StagePythonLibraryAsync(work, tools, python, token);
        var run = Directory.CreateDirectory(Path.Combine(work.DirectoryPath, "run")).FullName;
        if (macroArguments is not null)
        {
            await CopyInputAsync(directory, run, "pins.ve", token);
            // 普通 IP 的 -m 指向输入文件。-s 下的 user_logic.v 是厂商生成的空模板，不能传入用户源码。
            if (macroArguments is ["-m", var macro])

            {
                await CopyInputAsync(directory, run, macro, token);
            }
        }
        var request = new ProcessRequest(program, Arguments(script), run, timeout, Output: output);
        var result = await WindowsOfflineTool.RunAsync(work, request, token);
        if (!result.Success || macroArguments is null)
        {
            return result;
        }

        // 构建区和会话区可能跨卷。先校验完整组产物，再在目标卷内重命名，避免写穿已有链接。
        var verified = Directory.CreateDirectory(PathBoundary.Resolve(directory, ".ve-" + Guid.NewGuid().ToString("N"))).FullName;
        string[] files = macroArguments is ["-s", "-m", "user_logic.v"]
            ? ["pins.hx", "pins.vex", netlist, "user_logic.v"] : ["pins.hx", "pins.vex", netlist];
        try
        {
            foreach (var name in files)
            {
                if (!await YosysStaging.CopyOutputAsync(work, verified, name, required: true, token))

                {
                    return result with
                    {
                        ExitCode = 1,
                        StandardError = result.StandardError + "\nVE 转换缺少有效产物：" + name
                    };
                }
            }
            token.ThrowIfCancellationRequested();
            foreach (var name in files)

            {
                File.Move(Path.Combine(verified, name), PathBoundary.Resolve(directory, name), overwrite: true);
            }
            return result;
        }
        finally
        {
            foreach (var name in files)

            {
                File.Delete(PathBoundary.Resolve(verified, name));
            }
            Directory.Delete(verified);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task CopyInputAsync(string directory, string run, string name, CancellationToken token)
    {
        // 固定构建区可以跨次复用。禁止把链接指向的外部文件当作 VE 或 IP 输入送进容器。
        var source = PathBoundary.Resolve(directory, name);
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1, true);
        WindowsFileIdentity.RequireSingleLink(input.SafeFileHandle, source);
        await using var output = new FileStream(PathBoundary.Resolve(run, name), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, true);
        await input.CopyToAsync(output, token);
    }
}
