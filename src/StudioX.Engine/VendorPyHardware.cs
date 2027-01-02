namespace StudioX.Engine;

using StudioX.Engine.Debugging;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>PY32F003/F030/F031 的 SWD 配置。驱动来自普冉独立组件，不加载工程脚本。</summary>
internal static class VendorPyHardware
{
    // PY32F030 数据手册 V2.9 表 1-1 至 1-10、F003 V2.7 表 1-1 至 1-6 及 §7。TR/TU 是订购包装，-E 等硅片版本不可删除。
    // 只接受已核对的非 PE 版本且 RAM 足够容纳厂商 4 KiB 工作区的型号。
    internal static string Model(string device)
    {
        var id = device.ToUpperInvariant();
        return id.EndsWith("TR", StringComparison.Ordinal) || id.EndsWith("TU", StringComparison.Ordinal) ? id[..^2] : id;
    }

    internal static bool SameKnownModel(string declared, string exported) =>
        FlashKiB(declared) != 0 && Model(declared) == Model(exported);

    // 原生包用容量宏标识工程。只有物料表中的完整料号才能反查所属组，不能由宏猜封装。
    internal static string? CapacityGroup(string model) => FlashKiB(model) switch
    {
        32 => model[..8].ToUpperInvariant() + "x6",
        48 => model[..8].ToUpperInvariant() + "x7",
        64 => model[..8].ToUpperInvariant() + "x8",
        _ => null
    };

    // 型号选择和硬件校验共用同一份完整料号目录。
    private static readonly Dictionary<string, uint> Parts = CreateCatalog();
    internal static IEnumerable<string> Models => Parts.Keys;
    internal static uint FlashKiB(string device) => Parts.GetValueOrDefault(Model(device));

    private static Dictionary<string, uint> CreateCatalog()
    {
        var parts = new Dictionary<string, uint>(StringComparer.Ordinal);
        void Add(uint flashKiB, params string[] models)
        {
            foreach (var model in models)
            {
                parts.Add(model, flashKiB);
            }
        }
        Add(32,
            "PY32F003F16P6", "PY32F003F26P6", "PY32F003F36P6", "PY32F003F56P6",
            "PY32F003F16U6", "PY32F003F26U6", "PY32F003W16S6", "PY32F003L16S6",
            "PY32F003F16U7", "PY32F003F16P7", "PY32F003F26P7", "PY32F003L16S7");
        Add(64,
            "PY32F003F18P6", "PY32F003F48P6", "PY32F003F68P6", "PY32F003F18U6",
            "PY32F003F18S6", "PY32F003W18S6", "PY32F003A18N6", "PY32F003L18S6",
            "PY32F003L28S6", "PY32F003L28D6", "PY32F003F18P7", "PY32F003W18S7");
        Add(32,
            "PY32F030K26T6", "PY32F030E26M6", "PY32F030F16U6", "PY32F030F26U6",
            "PY32F030F36U6", "PY32F030F26P6", "PY32F030F46P6", "PY32F030K16T7",
            "PY32F030F26P7");
        Add(48,
            "PY32F030F17P6", "PY32F030F27P6", "PY32F030F27P7");
        Add(64,
            "PY32F030K18T6", "PY32F030K28T6", "PY32F030K28U6", "PY32F030E18M6",
            "PY32F030F18U6", "PY32F030F28U6", "PY32F030F18P6", "PY32F030F28P6",
            "PY32F030F38P6", "PY32F030K28T7", "PY32F030K28U7", "PY32F030F28U7");
        // PY32F031 数据手册 V1.1 表 1-1、1-2。表中的 x6、x7 为版本，容量宏均为 PY32F031x8。
        Add(64,
            "PY32F031C18T6", "PY32F031C18U6", "PY32F031C28U6", "PY32F031H18U6",
            "PY32F031K18T6", "PY32F031K18U6", "PY32F031F18P6", "PY32F031L18D6",
            "PY32F031C18T7", "PY32F031K28U7", "PY32F031F28L7");
        return parts;
    }

    internal static bool Supports(ProjectManifest project) =>
        project.Kind == ProjectKind.Vendor && project.Vendor is { Generator: "PY32Studio" or LegacyMdkService.Generator, MdkBuildOnly: false } &&
        project.ToolsetId == CubeMxImportService.ToolsetId && project.ToolsetVersion == CubeMxImportService.ToolsetVersion &&
        project.CompilerId == CubeMxImportService.CompilerId && FlashKiB(project.DeviceId) != 0;

    internal static void CheckExport(string device, VendorBuildPlan plan)
    {
        var flash = FlashKiB(device);
        if (flash == 0)
        {
            return;
        }
        var expectedMacro = CapacityGroup(device)!;
        if (plan.CpuFlags is not ["-mcpu=cortex-m0plus", "-mthumb"] ||
            plan.FlashBytes > flash * 1024 || plan.RamBytes > flash * 128 ||
            !plan.Defines.Where(d => d.StartsWith("PY32F003", StringComparison.OrdinalIgnoreCase) ||
                d.StartsWith("PY32F030", StringComparison.OrdinalIgnoreCase) ||
                d.StartsWith("PY32F031", StringComparison.OrdinalIgnoreCase)).SequenceEqual([expectedMacro]))

        {
            throw new StudioXException("VENDOR_CONFLICT", $"请核对 {device} 的内核、容量、器件宏 {expectedMacro} 以及芯片版本。");
        }
    }

    internal static DebugTargetProfile? DebugTarget(DeviceDefinition device)
    {
        var flash = FlashKiB(device.Id);
        return flash != 0 && device.OpenOcd is { TargetScript: "", Probes: [{ Id: "cmsis-dap", Transport: "swd" }] } &&
            device.ToolsetId == CubeMxImportService.ToolsetId && device.ToolsetVersion == CubeMxImportService.ToolsetVersion &&
            device.CompilerId == CubeMxImportService.CompilerId && device.Architecture == "arm" &&
            device.CpuFlags is ["-mcpu=cortex-m0plus", "-mthumb"] &&
            device.FlashOrigin == 0x08000000 && device.RamOrigin == 0x20000000 && device.FlashBytes == flash * 1024 &&
            device.RamBytes == flash * 128 && device.OpenOcd.ApplicationFlashBytes == device.FlashBytes
            ? new(device.Id, "Cortex-M0+", false) : null;
    }

    internal static DownloadConfiguration Resolve(ProjectManifest project, VendorBuildPlan plan, string data)
    {
        var flash = FlashKiB(project.DeviceId);
        var definition = Definition(flash * 1024);
        var device = new DeviceDefinition(project.DeviceId, project.DeviceId, "arm", plan.FlashOrigin, plan.FlashBytes,
            plan.RamOrigin, plan.RamBytes, project.ToolsetId, project.ToolsetVersion, project.CompilerId, plan.CpuFlags,
            plan.Defines, plan.IncludeDirectories, plan.Sources, plan.LinkerScript, [], [], [], definition);
        CheckExport(device.Id, plan);
        if (!Supports(project) || DebugTarget(device) is null)

        {
            throw new StudioXException("VENDOR_TARGET", $"请核对 {project.DeviceId} 的内核、容量、器件宏以及芯片版本。");
        }
        return Configuration(device) with
        {
            VendorDriver = VendorOpenOcd.Py32(data)
        };
    }

    internal static OpenOcdDefinition Definition(uint flashBytes) => new("",
        [new("cmsis-dap", "DAP-Link (CMSIS-DAP)", "interface/cmsis-dap.cfg", "swd", 1000)], flashBytes);

    internal static DownloadConfiguration Configuration(DeviceDefinition device)
    {
        var definition = device.OpenOcd!;
        var dap = definition.Probes[0];
        return new(device, definition, new(dap.Id, dap.DefaultSpeedKhz),
            Script(device.Id, device.FlashBytes / 1024, device.Id[..8].ToLowerInvariant()));
    }

    // 采用各自的厂商 SWD TAP 和 Flash 算法，省略会主动写时钟、看门狗及低功耗寄存器的示例回调。
    // F030 V1.7 §28.3 / F003 V1.5 §27.3 / F031 V0.6 §32.3 给出了 DBG_IDCODE 的工厂镜像。§4.3 的 UID 固定码跨系列共用。
    // Cygwin 命令行保持 ASCII，只让已核对的完整料号和常量进入脚本。
    // GCC DFP 1.0.2 的 py32x_probe 读取同一 FLASHSIZE_BASE。F031 用低两位、16 KiB 步进，F003/F030 用低三位、8 KiB 步进。
    // 全 1 不能解成 64 KiB，也不沿用厂商驱动在读取失败时的默认容量。
    private static string Script(string device, uint flash, string driver)
    {
        var (mask, stepKiB) = driver == "py32f031" ? (3, 16) : (7, 8);
        return FormattableString.Invariant($$"""
        swd newdap {{driver}} cpu -irlen 4 -ircapture 0x1 -irmask 0xf -expected-id 0x0bc11477
        dap create {{driver}}.dap -chain-position {{driver}}.cpu
        set _TARGETNAME {{driver}}.cpu
        target create $_TARGETNAME cortex_m -endian little -dap {{driver}}.dap
        {{driver}}.cpu configure -work-area-phys 0x20000000 -work-area-size 0x1000 -work-area-backup 0
        flash bank {{driver}}.flash {{driver}} 0x08000000 0 0 0 {{driver}}.cpu
        adapter srst delay 100
        reset_config srst_nogate
        cortex_m reset_config sysresetreq
        proc studiox_read {addr} {
            if {[catch {read_memory $addr 32 1} data] || [llength $data] != 1} {
                error "STUDIOX_TARGET_READ {{device}} at $addr: $data"
            }
            return [lindex $data 0]
        }
        proc studiox_flash_bank {} {
            flash probe 0
            return [lindex [flash list] 0]
        }
        proc studiox_identity {} {
            if {(([studiox_read 0xe000ed00] >> 4) & 0xfff) != 0xc60} {
                error "STUDIOX_TARGET_MISMATCH {{device}} CPU"
            }
            set id [studiox_read 0x40015800]
            if {$id == 0 || $id == 0xffffffff || $id != [studiox_read 0x1fff0ff8]} {
                error "STUDIOX_TARGET_MISMATCH {{device}} DBG_IDCODE"
            }
            set last [studiox_read 0x1fff0e0c]
            if {($last & 0xff) != 0x78} {
                error "STUDIOX_TARGET_MISMATCH {{device}} UID_MARKER"
            }
            set density [expr {[studiox_read 0x1fff0ffc] & 0xffff}]
            if {$density == 0xffff || (($density & {{mask}}) + 1) * {{stepKiB}} != {{flash}}} {
                error "STUDIOX_TARGET_MISMATCH {{device}} FlashKiB"
            }
            set first [studiox_read 0x1fff0e00]
            if {$first == 0 || $first == 0xffffffff} {error "STUDIOX_TARGET_MISMATCH {{device}} UID"}
            return [format "%08x%08x%08x%08x" $first [studiox_read 0x1fff0e04] [studiox_read 0x1fff0e08] $last]
        }
        {{VendorBoardBinding.CheckScript(device)}}
        proc studiox_check_target {} {
            studiox_check_board
            array set bank [studiox_flash_bank]
            if {$bank(base) != 0x08000000 || $bank(size) != {{flash * 1024}}} {
                error "STUDIOX_TARGET_MISMATCH {{device}} FlashBank"
            }
        }
        """).ReplaceLineEndings("\n");
    }
}
