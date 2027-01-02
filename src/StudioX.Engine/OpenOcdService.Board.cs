namespace StudioX.Engine;

using System.Globalization;
using StudioX.Foundation;

public sealed partial class OpenOcdService
{
    public bool NeedsPy32Driver(DownloadConfiguration configuration) =>
        configuration.VendorDriver?.IsPy32 == true && !VendorOpenOcd.Py32(catalog.UserDataDirectory).HasInstallation;

    public Task ImportPy32DriverAsync(string archive, CancellationToken token) =>
        Task.Run(() => VendorOpenOcd.Py32(catalog.UserDataDirectory).ImportPy32(archive, token), token);

    // 只由下载设置的显式绑定动作调用。没有擦写、复位、停止内核或改变保护状态的步骤。
    public Task BindBoardAsync(string projectDirectory, DownloadOptions options, string marking, CancellationToken token) =>
        Task.Run(async () =>
        {
            var project = await ProjectService.ReadAsync(projectDirectory, token);
            var config = await ConfigurationAsync(projectDirectory, project, token, options);
            if (config is not { RequiresBoardBinding: true, BoardBinding: { } binding, VendorDriver: { } driver })

            {
                throw new StudioXException("VENDOR_BINDING", "当前工程不能绑定芯片。");
            }
            binding.CheckMarking(marking);
            var tools = await catalog.ResolveAsync(project.ToolsetId, project.ToolsetVersion, project.CompilerId, token);
            using var handles = driver.Acquire();
            using var ownership = ProbeLease.Acquire();
            var uid = await ReadBoardAsync(config, tools, token);
            if (await ProjectService.ReadAsync(projectDirectory, token) != project)

            {
                throw new StudioXException(binding.Code("BINDING"), "绑定期间工程目标发生变化，请重新确认。");
            }
            if (config.IsPy32Pack)
            {
                // 原生包没有厂商导出文件。读板后重新核对容量组、工具链和包内硬件定义。
                if (await ConfigurationAsync(projectDirectory, project, token, options) is not { IsPy32Pack: true } current ||
                    current.Device.Id != config.Device.Id || current.Options != config.Options)

                {
                    throw new StudioXException(binding.Code("BINDING"), "绑定期间器件包或芯片选择已变化，请重新核对。");
                }
            }
            else

            {
                await VendorProjectService.EnsureCurrentAsync(projectDirectory, project, token);
            }
            await binding.BindAsync(marking, uid, token);
        }, token);

    // 持有当前探针和组件租约。先在主机比对本机记录，再在实际下载/调试进程内复核同一颗芯片。
    internal static async Task<IDisposable?> VerifyBoardAsync(DownloadConfiguration config, ResolvedToolset tools,
        ToolWorkspace? workspace, CancellationToken token)
    {
        if (!config.RequiresBoardBinding)
        {
            return null;
        }
        if (config.BoardBinding is not { } binding || workspace is null || config.Options.BoardFingerprint is not { } expected ||
            await binding.LoadAsync(token) != expected)

        {
            throw new StudioXException(config.BoardBinding?.Code("BINDING") ?? "VENDOR_BINDING", "当前工程的芯片绑定缺失或已变更，请重新核对。");
        }
        var uid = await ReadBoardAsync(config, tools, token);
        if (await binding.LoadAsync(token) != expected)

        {
            throw new StudioXException(binding.Code("BINDING"), "连接期间芯片绑定已变化，操作已取消。");
        }
        return await StageBoardIdentityAsync(binding, workspace, uid, expected, token);
    }

    internal static async Task<IDisposable> StageBoardIdentityAsync(VendorBoardBinding binding, ToolWorkspace workspace, string uid,
        string expected, CancellationToken token)
    {
        if (!string.Equals(binding.Fingerprint(uid), expected, StringComparison.Ordinal))

        {
            throw new StudioXException(binding.Code("BOARD_CHANGED"), "接入的芯片与已绑定的芯片不同。请核对接线，换板后请在下载设置中重新绑定。");
        }
        // 不把 UID 写进工程、命令行、调试日志或用户设置。文件仅在本次私有工作目录中供 Tcl 比较。
        var path = PathBoundary.Resolve(workspace.DirectoryPath, "studiox-board.id");
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))

        {
            await file.WriteAsync(System.Text.Encoding.ASCII.GetBytes(uid), token);
        }
        return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    internal static string[] BoardIdentifyArguments(DownloadConfiguration config, ResolvedToolset tools)
    {
        if (!config.RequiresBoardBinding || config.Options.ProbeId != "cmsis-dap" || config.TargetScriptText is null)

        {
            throw new StudioXException("VENDOR_BINDING", "请使用专用驱动与 CMSIS-DAP。");
        }
        Validate(config.OpenOcd, config.Options);
        var legacy = config.VendorDriver!.UsesCygwin;
        List<string> args = legacy ? [] : ["-s", tools.ResourceDirectory("openocdScripts")];
        foreach (var port in new[] { "gdb", "tcl", "telnet" })

        {
            args.AddRange(["-c", port + (legacy ? "_port disabled" : " port disabled")]);
        }
        args.AddRange(["-c", "adapter driver cmsis-dap", "-c", "transport select swd"]);
        if (!string.IsNullOrWhiteSpace(config.Options.Serial))

        {
            args.AddRange(["-c", "adapter serial " + TclString(config.Options.Serial)]);
        }
        args.AddRange(["-c", config.TargetScriptText, "-c",
            "adapter speed " + Stm32SwdPolicy.SpeedKhz(config).ToString(CultureInfo.InvariantCulture),
            "-c", "init; echo STUDIOX_BOARD_ID=[studiox_identity]; shutdown"]);
        return args.ToArray();
    }

    private static async Task<string> ReadBoardAsync(DownloadConfiguration config, ResolvedToolset tools, CancellationToken token)
    {
        var result = await new ProcessRunner().RunAsync(new(config.OpenOcdExecutable(tools), BoardIdentifyArguments(config, tools),
            "", TimeSpan.FromSeconds(15), ToolsetEnvironment.Create(tools), RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
        {
            RequiresDeviceAccess = true
        }, token);
        return ParseBoardIdentity(config.BoardBinding!, result);
    }

    internal static string ParseBoardIdentity(VendorBoardBinding binding, ProcessResult result)
    {
        const string prefix = "STUDIOX_BOARD_ID=";
        var lines = (result.StandardOutput + "\n" + result.StandardError)
            .Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var values = lines.Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (!result.Success || result.OutputTruncated || values.Length != 1 ||
            lines.Any(line => line.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) || line.Contains("STUDIOX_TARGET_")))
        {
            var details = lines.Where(line => !line.Contains(prefix, StringComparison.Ordinal));
            throw new StudioXException(binding.Code("READ"), "读取芯片身份失败。请核对目标、容量、探针和 SWD 接线。\n" +
                string.Join('\n', details.TakeLast(24)));
        }
        var uid = values[0][prefix.Length..];
        _ = binding.Fingerprint(uid);
        return uid;
    }
}
