namespace StudioX.Engine.Debugging;

using System.Globalization;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>器件包声明的 OpenOCD 会话；附加并核对固件，不隐式下载。</summary>
public static class OpenOcdDebugPlanner
{
    public static string? Stm32ProbeUnavailableMessage(DownloadOptions options) => options.ProbeId switch
    {
        "stlink" or "cmsis-dap" => null,
        "jlink" => "当前 STM32 工程的 J-Link 仅支持下载。调试请选择 ST-Link 或 DAP-Link (CMSIS-DAP)。",
        _ => "请在烧录器下拉框选择 ST-Link 或 DAP-Link (CMSIS-DAP) 进行调试。"
    };

    public static DebugProbeDefinition ResolveProbe(DownloadConfiguration configuration)
    {
        configuration = Ag32ProbeConfiguration.Normalize(configuration);
        var target = ResolveTarget(configuration);
        if (target.IsRp2350 && (configuration.Options.ProbeId != "cmsis-dap" || configuration.OpenOcd.Probes.Count != 1))
        {
            throw new StudioXException("DEBUG_PROBE", "RP2350 当前使用 DAP-Link (CMSIS-DAP) 调试。");
        }
        if (target.IsRp2350 && (configuration.TargetScriptText is not null ||
            configuration.OpenOcd.TargetScript != configuration.Device.OpenOcd!.TargetScript ||
            configuration.OpenOcd.ApplicationFlashBytes != configuration.Device.OpenOcd.ApplicationFlashBytes))
        {
            throw new StudioXException("DEBUG_CONFIG", "RP2350 调试需要器件包内匹配的板型与 Flash 配置。");
        }
        if (target.IsAg32 && configuration.Options.ProbeId is not ("cmsis-dap" or "jlink"))
        {
            throw new StudioXException("DEBUG_PROBE", "AG32VF303 调试请选择 DAP 或 J-Link（V9 及以上）。");
        }
        if (target.IsWch && (configuration.Options.ProbeId != "wch-link" || configuration.OpenOcd.Probes.Count != 1))
        {
            throw new StudioXException("DEBUG_PROBE", "当前 WCH 器件使用 WCH-Link / WCH-LinkE 的 RISC-V / SDI 模式调试。");
        }
        if (!target.IsAg32 && !target.IsWch && !target.IsRp2350 && Stm32ProbeUnavailableMessage(configuration.Options) is { } issue)
        {
            throw new StudioXException("DEBUG_PROBE", issue);
        }
        var probe = configuration.OpenOcd.Probes.SingleOrDefault(p => p.Id == configuration.Options.ProbeId)
            ?? throw new StudioXException("DEBUG_PROBE", "当前器件未提供所选烧录器的调试配置。");
        if (target.IsWch)
        {
            if (probe.Transport != "sdi" || probe.InterfaceScript != "interface/wch-link.cfg" || configuration.TargetScriptText is not null ||
                configuration.OpenOcd.TargetScript != configuration.Device.OpenOcd!.TargetScript ||
                configuration.OpenOcd.ApplicationFlashBytes != configuration.Device.OpenOcd.ApplicationFlashBytes)
            {
                throw new StudioXException("DEBUG_CONFIG", "WCH 调试需要器件包内匹配的 WCH-Link SDI 配置。");
            }
            return probe with
            {
                DisplayName = "WCH-Link / WCH-LinkE"
            };
        }
        if (probe.Transport != "swd" || probe.InterfaceScript != $"interface/{probe.Id}.cfg")
        {
            throw new StudioXException("DEBUG_CONFIG", "当前调试需要所选烧录器对应的 OpenOCD 接口脚本及 SWD 配置。");
        }
        return probe with
        {
            DisplayName = probe.Id == "cmsis-dap" ? "DAP-Link (CMSIS-DAP)" : probe.Id == "jlink" ? "J-Link（V9 及以上）" : "ST-Link"
        };
    }

    public static DebugTargetProfile ResolveTarget(DownloadConfiguration configuration) =>
        DebugTargetProfile.Find(configuration.Device)
        ?? throw new StudioXException("DEBUG_TARGET",
            "请核对调试目录中支持的准确型号、内核、存储布局及开发环境组件。当前器件：" + configuration.Device.Id);

    public static bool SupportsStLinkHla(DownloadConfiguration configuration) => Stm32SwdPolicy.SupportsHla(configuration);

    public static int DebugSpeedKhz(DownloadConfiguration configuration) => Stm32SwdPolicy.SpeedKhz(configuration);

    public static OpenOcdDebugPlan Create(string project, DownloadConfiguration configuration, ResolvedToolset tools, string elf,
        int port = 3333, int? tclPort = null, bool connectUnderReset = false, bool useStLinkHla = false)
    {
        configuration = Ag32ProbeConfiguration.Normalize(configuration);
        var probe = ResolveProbe(configuration);
        var profile = ResolveTarget(configuration);
        if (useStLinkHla && !SupportsStLinkHla(configuration))
        {
            throw new StudioXException("DEBUG_STLINK_HLA", "旧版 ST-Link 兼容模式仅支持已核对的 STM32 和 ST-Link。");
        }
        if (connectUnderReset && !Stm32SwdPolicy.SupportsReset(configuration))
        {
            throw new StudioXException("DEBUG_RESET_CONNECT", "复位连接需要受支持的 STM32、ST-Link 与 NRST。随包 STM32H7 脚本不支持此模式，请使用普通附加。");
        }
        if (port is < 1024 or > 65535 || tclPort is < 1024 or > 65535 || tclPort == port || configuration.Options.SpeedKhz is < 100 or > 15000)
        {
            throw new StudioXException("DEBUG_OPTIONS", "调试端口或接口速度不合法。");
        }
        if (profile.IsWch && (configuration.Options.SpeedKhz is not (400 or 4000 or 6000) || !string.IsNullOrWhiteSpace(configuration.Options.Serial)))
        {
            throw new StudioXException("DEBUG_OPTIONS", "WCH-Link 支持 400、4000、6000 kHz；当前仅支持单台连接，请留空序列号。");
        }
        var scripts = tools.ResourceDirectory("openocdScripts");
        var interfaceFile = PathBoundary.Resolve(scripts, Stm32SwdPolicy.InterfaceScript(configuration, probe, useStLinkHla));
        if (profile.IsWch)
        {
            interfaceFile = PathBoundary.Resolve(project, "device/" + probe.InterfaceScript);
        }
        var target = configuration.TargetScriptText is null ? PathBoundary.Resolve(project, "device/" + configuration.OpenOcd.TargetScript) : null;
        if (!File.Exists(interfaceFile) || target is not null && !File.Exists(target))
        {
            throw new StudioXException("DEBUG_CONFIG", "缺少 OpenOCD 目标配置。");
        }
        var cygwin = configuration.VendorDriver?.UsesCygwin == true;
        var legacy = profile.IsWch || cygwin;
        List<string> openocd = cygwin ? [] : ["-s", scripts];
        openocd.AddRange(["-c", "bindto 127.0.0.1", "-c", (legacy ? "gdb_port " : "gdb port ") + port.ToString(CultureInfo.InvariantCulture),
            "-c", (legacy ? "tcl_port " : "tcl port ") + (tclPort?.ToString(CultureInfo.InvariantCulture) ?? "disabled"),
            "-c", legacy ? "telnet_port disabled" : "telnet port disabled", cygwin ? "-c" : "-f", cygwin ? "adapter driver cmsis-dap" : interfaceFile,
            "-c", "transport select " + probe.Transport]);
        // 中文 CubeMX 工程的两个工具共用私有目录，符号加载和 monitor 校验都只传同一 ASCII 文件名。
        var elfPath = Path.GetFullPath(elf);
        List<string> sourceMap = [];
        if (configuration.MappedMdkSources)
        {
            // 工具链绝对路径只在本机调试会话解析，不随转换后的 ELF 传到其他电脑。
            var gccRoot = Path.GetDirectoryName(Path.GetDirectoryName(tools.Tool("gcc"))!)!;
            sourceMap.Add(Substitute(VendorCMake.ArmGccPrefix, gccRoot));
        }
        if (configuration.RequiresPrivateImageDirectory(elfPath))
        {
            elfPath = Path.GetFileName(elfPath);
            // 私有构建把工程根记为 .，让 GDB 返回原工程的源码位置。
            sourceMap.Add(Substitute(".", Path.GetFullPath(project)));
        }
        else if (target is not null && !System.Text.Ascii.IsValid(Path.GetFullPath(project)) &&
            Stm32DebugTarget.Find(configuration.Device) is not null)
        {
            // 器件包工程的 GDB 和 OpenOCD 均以工程根为工作目录。仅在核对目标脚本后
            // 转成相对路径，避免 GDB/MI、monitor 与 Win32 以不同编码解释中文目录。
            target = Path.GetRelativePath(project, target).Replace('\\', '/');
            elfPath = Path.GetRelativePath(project, elfPath);
        }
        else if (profile.IsAg32)
        {
            // AGM 的 Windows GDB 和 OpenOCD 从工程工作目录读取快照。
            elfPath = Path.GetRelativePath(project, elfPath);
        }
        elfPath = elfPath.Replace('\\', '/');
        // CMSIS-DAP 保留 OpenOCD 默认 auto 后端，兼容 v2 USB bulk 与 v1 HID；不固定 USB VID/PID。
        if (configuration.Options.Serial is { Length: > 0 } serial)
        {
            if (serial.Length > 100 || serial.Any(char.IsControl))
            {
                throw new StudioXException("DEBUG_OPTIONS", "烧录器序列号不合法。");
            }
            openocd.AddRange(["-c", "adapter serial " + TclQuote(serial)]);
        }
        openocd.AddRange(target is null ? ["-c", configuration.TargetScriptText!] : ["-f", target]);
        if (connectUnderReset)
        {
            openocd.AddRange(["-c", "reset_config srst_only srst_nogate connect_assert_srst"]);
        }
        openocd.AddRange(["-c", "adapter speed " + DebugSpeedKhz(configuration).ToString(CultureInfo.InvariantCulture)]);
        openocd.AddRange(["-c", legacy ? "gdb_flash_program disable" : "gdb flash_program disable"]);
        // 附加正在运行的程序时，CRC 工作区会覆盖 SRAM 全局变量。
        // 调试校验走主机读回比较，不向目标 RAM 放置校验算法。
        // 沁恒脚本的 TAP 为 wch_riscv.cpu，实际 target 名称还带 .0。
        var targetName = profile.IsWch ? "$_TARGETNAME.0" : "$_TARGETNAME";
        if (tclPort is not null)
        {
            openocd.AddRange(["-c", "set studiox_plot_target " + targetName]);
        }
        // RP2350 的 GDB 内存映射会先探测 QSPI，须暂时保留带备份的工作区；完成身份检查后再禁用。
        openocd.AddRange(["-c", targetName + (profile.IsRp2350 ? " configure -work-area-backup 1" : " configure -work-area-size 0 -work-area-backup 1")]);
        // detach 的 GDB 成功响应不等同于目标已运行；由 OpenOCD 明确检查并回报。
        // HLA 的目标类型为 hla_target，没有 cortex_m 命令。不能让可选的清理步骤阻止 resume。
        var detach = profile.IsAg32 ? "studiox_ag32_detach; " : profile.IsWch || useStLinkHla ? "" : "cortex_m vector_catch none; ";
        if (profile.IsRp2350)
        {
            openocd.AddRange(["-c", targetName + " configure -event gdb-detach {studiox_rp2350_detach}"]);
        }
        else
        {
            openocd.AddRange(["-c", targetName + " configure -event gdb-detach { " + detach + "resume; poll; if {[[target current] curstate] ne \"running\"} { error \"Target did not resume\" }; echo STUDIOX_DETACHED_RUNNING }"]);
        }
        // init 必须排在 Flash 写入禁用、工作区和退出行为声明之后；不自动重试复位。
        if (connectUnderReset)
        {
            openocd.AddRange(["-c", "init; reset halt; echo STUDIOX_RESET_HALTED"]);
        }
        else if (configuration.RequiresBoardBinding)
        {
            // GDB 建连可能触发默认 halt 和 Flash 地图查询，必须先在当前进程核对绑定。
            openocd.AddRange(["-c", "init; studiox_check_board"]);
        }
        return new(configuration.OpenOcdExecutable(tools), openocd.ToArray(), tools.Tool("gdb"), ["--interpreter=mi2", "--nx", "--quiet"],
            ["-gdb-set auto-load off", "-gdb-set mi-async on", "-gdb-set pagination off", "-gdb-set confirm off", "-gdb-set may-call-functions off", "-gdb-set remotetimeout 60",
             // 不套用 F407 的比较器数量；OpenOCD 按实际目标资源插入，资源耗尽时保留原始诊断。
             "-gdb-set remote hardware-breakpoint-limit unlimited",
             .. (profile.IsWch ? new[] { "-gdb-set architecture riscv:rv32", "-gdb-set mem inaccessible-by-default off" } : Array.Empty<string>()),
             .. sourceMap,
             "-file-exec-and-symbols " + MiRecord.Quote(elfPath)],
            ["-target-select extended-remote 127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture),
             .. (configuration.RequiresBoardBinding ? new[] { "-interpreter-exec console \"monitor studiox_check_board\"" } : Array.Empty<string>()),
             "-interpreter-exec console \"monitor halt\"", "-interpreter-exec console \"monitor studiox_check_target\"",
             .. (profile.IsRp2350 ? new[] { "-interpreter-exec console \"monitor studiox_rp2350_readonly\"" } : Array.Empty<string>()),
             "-interpreter-exec console " + MiRecord.Quote("monitor verify_image " + TclQuote(elfPath) + " 0 elf")]);
    }

    private static string Substitute(string prefix, string directory) =>
        "-interpreter-exec console " + MiRecord.Quote("set substitute-path " + prefix + " " + MiRecord.Quote(directory.Replace('\\', '/')));

    private static string TclQuote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("[", "\\[").Replace("]", "\\]") + "\"";
}
