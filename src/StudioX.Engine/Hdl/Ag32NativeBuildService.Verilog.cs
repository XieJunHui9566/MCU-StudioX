namespace StudioX.Engine.Hdl;

using StudioX.Foundation;

public sealed partial class Ag32NativeBuildService
{
    /// <summary>仅综合当前设计的 RTL，检查语法、层次与实例连接。复用联合构建的设计输入，不发布固件或位流。</summary>
    public Task<BuildReport> CheckVerilogAsync(string root, CancellationToken token = default,
        IProgress<string>? progress = null, IProgress<string>? output = null, Ag32NativeBuildSettings? draft = null) =>
        Task.Run(() => CheckVerilogCoreAsync(Path.GetFullPath(root), token, progress, output, draft), token);

    private async Task<BuildReport> CheckVerilogCoreAsync(string root, CancellationToken token,
        IProgress<string>? progress, IProgress<string>? output, Ag32NativeBuildSettings? draft)
    {
        var project = await HdlSchematicInputs.RequireProjectAsync(root, token);
        using var storage = ProjectBuildStorage.Acquire(root, "ag32-logic");
        var logic = project.Logic!;
        var settings = draft ?? await ReadDesignAsync(root, logic.VerilogFile, token);
        // 语法检查与时序约束、引脚分配无关，未完成这些配置时仍应能诊断 RTL。
        ValidateSettings(root, settings with
        {
            SdcFiles = []
        });
        progress?.Report("校验 AG32 Verilog 综合工具…");
        var native = await catalog.ResolveAsync(logic.ToolsetId, logic.ToolsetVersion, logic.CompilerId, token);
        var lockPath = PathBoundary.Resolve(root, ToolLockPath);
        if (File.Exists(lockPath))
        {
            // 旧锁还包含前缀形式的引脚工具指纹。本次只使用综合工具，不升级或改写锁。
            var previous = await JsonStore.ReadAsync<ToolchainLock>(lockPath, token);
            if (previous.FormatVersion != 1 || previous.ToolsetId != logic.ToolsetId || previous.ToolsetVersion != logic.ToolsetVersion ||
                previous.Fingerprint?.Split(':').Last() != native.Fingerprint)

            {
                throw new StudioXException("TOOLCHAIN_LOCK", "Verilog 综合工具与工程锁定不一致。");
            }
        }

        var run = storage.Prepare("ag32-verilog");
        var source = Path.Combine(run, "source");
        var input = settings.Inputs;
        var hashes = await HdlSchematicInputs.SnapshotAsync(root, source, input, token);
        var includes = HdlSchematicInputs.PrepareIncludes(source, input, hashes.Keys, token, useSourcePaths: true);
        var flags = string.Join(" ", includes.Keys.Select(path => "-I" + path).Concat(input.Defines.Select(d => "-D" + d)));
        var files = string.Join(" ", input.Sources.Select(HdlSchematicEngine.Quote));
        // 仅载入原生单元的端口声明，使例化厂商 RAM / PLL 的代码也可以脱离 VE 和 Supra 检查。
        var script = $"""
            read_verilog -sv -nodpi -DSTUDIOX_AG32_NATIVE -DALTA_SYN {flags} {files}
            read_verilog -sv -nodpi -lib -DALTA_LIB +/agm/rodina/cells_sim.v +/agm/rodina/alta_sim.v
            read_verilog -sv -nodpi -lib -DALTA_SYN +/agm/common/m9k_bb.v +/agm/common/altpll_bb.v +/agm/common/alta_bb.v
            hierarchy -check -top user_logic
            proc
            check
            tee -o ../stat.txt stat
            """;
        await File.WriteAllTextAsync(Path.Combine(run, "check.ys"), script + "\n", token);
        progress?.Report($"检查 Verilog 语法与模块连接（{input.Sources.Length} 个设计文件）…");
        var result = await YosysRunner.RunAsync(new(native.Tool("mapper"), ["-Q", "-T", "-q", "-l", "../yosys.log", "-s", "../check.ys"],
            source, TimeSpan.FromMinutes(2), ToolsetEnvironment.Create(native), ContainProcessTree: true),
            run, native, null, "stat.txt", "yosys.log", token);
        var logPath = Path.Combine(run, "yosys.log");
        var diagnostics = result.StandardOutput + "\n" + result.StandardError;
        if (!File.Exists(logPath))
        {
            await File.WriteAllTextAsync(logPath, diagnostics, token);
        }
        foreach (var (alias, prefix) in includes.Where(item => item.Key.StartsWith("../includes/", StringComparison.Ordinal)))

        {
            diagnostics = diagnostics.Replace(alias + "/", prefix, StringComparison.Ordinal);
        }
        if (result.TimedOut)
        {
            diagnostics += "\nVerilog 综合检查超时。";
        }
        if (result.OutputTruncated)
        {
            diagnostics += "\n诊断输出已截断，完整日志见 " + logPath;
        }
        if (!string.IsNullOrWhiteSpace(diagnostics))
        {
            output?.Report(diagnostics.TrimEnd() + Environment.NewLine);
        }
        if (result.Success)
        {
            var current = draft ?? await ReadSettingsAsync(root, token);
            if (!current.Sources.SequenceEqual(input.Sources) || !current.Defines.SequenceEqual(input.Defines) ||
                !current.IncludeDirectories.SequenceEqual(input.IncludeDirectories) ||
                !await HdlSchematicInputs.IsCurrentAsync(root, hashes, input, token))

            {
                throw new StudioXException("HDL_SOURCE_CHANGED", "综合期间设计输入有变化，请重新检查。");
            }
        }
        return new(result.Success, diagnostics, [], logPath, result.ExitCode, result.TimedOut);
    }
}
