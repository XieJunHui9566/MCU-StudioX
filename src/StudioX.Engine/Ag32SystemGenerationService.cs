namespace StudioX.Engine;

using StudioX.Foundation;

/// <summary>编译 MCU 前从最新 VE 生成系统层，文本编辑与图形编辑遵守同一套时钟和命名规则。</summary>
internal sealed class Ag32SystemGenerationService(ToolsetCatalog catalog)
{
    internal async Task PrepareAsync(string root, ProjectManifest project, CancellationToken token)
    {
        if (project.PinMapping is not { } settings || Ag32DeviceCatalog.Find(project.DeviceId) is not { } profile ||
            !File.Exists(PathBoundary.Resolve(root, Ag32SystemSupport.HeaderPath)))
        {
            return;
        }
        var source = await File.ReadAllBytesAsync(PathBoundary.Resolve(root, settings.PinMapFile), token);
        if (project.Logic != null)
        {
            var ips = Ag32SoftIpDesign.Read(source);
            var logic = await File.ReadAllTextAsync(PathBoundary.Resolve(root, project.Logic.VerilogFile), token);
            Ag32SoftIpGenerator.CheckDeclarations(Ag32SoftIpGenerator.Strip(logic, ips), ips);
            if (ips.Length != 0)
            {
                Ag32SoftIpDesign.RequirePins(ips, new Ag32PinPlanDocument(source, custom: true));
            }
        }
        if (Ag32Interconnect.HasLinks(source) && (project.Logic is null || !Hdl.Ag32CustomPinPorts.IsManaged(source)))

        {
            throw new StudioXException("AG32_INTERCONNECT", "片内互联要求启用 Verilog 且保留 VE 接口管理标记。");
        }
        if (project.Logic is not null && Ag32PeripheralSupport.Read(source).Enabled)
        {
            throw new StudioXException("AG32_ANALOG_CUSTOM_LOGIC", "自动模拟 IP 配置适用于普通 MCU / FreeRTOS 工程。自定义 FPGA 工程须自行集成模拟 IP 及 AHB 地址、DMA 和时序约束，不能只加入模拟配置注释。");
        }
        Ag32PeripheralSupport.Validate(project.DeviceId, source, new Ag32PinPlanDocument(source).Assignments);
        var tools = await catalog.ResolveAsync(settings.ToolsetId, settings.ToolsetVersion, settings.CompilerId, token);
        // 转换器的 VE 副本、网表及宏文件仅供当前系统代码生成使用。各次调用拥有独立租约，
        // 不让临时文件混入项目的引脚预览、逻辑构建或调试凭据，取消和异常也释放工作区。
        var logPath = PathBoundary.Resolve(root, ".build/ag32-system/latest/converter.log");
        using var workspace = new ToolWorkspace();
        var run = workspace.TemporaryDirectory;
        await File.WriteAllBytesAsync(Path.Combine(run, "pins.ve"), source is [0xef, 0xbb, 0xbf, ..] ? source[3..] : source, token);
        var macroArguments = await Ag32PeripheralSupport.PrepareLogicAsync(run, source, token);
        var result = await new ProcessRunner().RunAsync(new(tools.Tool("python"),
            ["-I", "-B", "-X", "utf8", tools.Tool("converter"), "-d", settings.TargetDevice, .. macroArguments, "-c", "pins.hx", "pins.ve", "pins.vx", "-x", "pins.vex"],
            run, TimeSpan.FromMinutes(2), ToolsetEnvironment.Create(tools),
            RemoveEnvironment: ToolsetEnvironment.AmbientVariables.Append("ALTA_HOME").ToArray())
        {
            WriteDirectories = [run]
        }, token);
        await Ag32SystemSupport.ReplaceAsync(logPath, System.Text.Encoding.UTF8.GetBytes(result.StandardOutput + result.StandardError), token);
        if (!result.Success || result.OutputTruncated)
        {
            throw new StudioXException("AG32_SYSTEM_CONVERTER", "生成系统代码的厂商转换失败：\n" + result.StandardOutput + result.StandardError);
        }
        await Ag32LocalInterruptRouting.ApplyAsync(run, source, token);
        var functions = await Ag32PinPlanCatalog.ReadAsync(tools, settings.TargetDevice, profile.PinCount, root, token);
        var header = await File.ReadAllTextAsync(Path.Combine(run, "pins.hx"), token);
        var files = Ag32SystemSupport.Render(source, header, functions.Functions);
        await Ag32SystemSupport.WriteAsync(root, files, settings.PinMapFile, source, null, token);
    }
}
