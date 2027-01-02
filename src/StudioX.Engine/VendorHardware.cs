namespace StudioX.Engine;

using System.Collections.Frozen;
using System.Text.Json;
using StudioX.Engine.Debugging;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>完整料号、内核、存储与驱动均经过核对后才开放厂商工程的硬件会话。</summary>
internal static class VendorHardware
{
    private sealed record Target(string Device, uint Flash, uint Ram, bool Fpu, uint? Identity)
    {
        internal VendorGdHardware? Gd
        {
            get; init;
        }
        internal bool MatchesCpu(IReadOnlyList<string> flags) =>
            Gd?.MatchesCpu(flags) ?? (flags.Contains("-mcpu=cortex-m4") && flags.Contains("-mthumb") &&
                flags.Count(s => s.StartsWith("-mcpu=", StringComparison.Ordinal)) == 1 &&
                (Fpu || !flags.Any(f => f is "-mfloat-abi=hard" or "-mfloat-abi=softfp")));
    }

    private static readonly Lazy<FrozenDictionary<string, Target>> Artery = new(() =>
    {
        using var stream = typeof(VendorHardware).Assembly.GetManifestResourceStream("StudioX.Engine.Resources.artery-targets.json")!;
        return JsonSerializer.Deserialize<Target[]>(stream, JsonStore.Options)!.ToFrozenDictionary(t => t.Device, StringComparer.OrdinalIgnoreCase);
    });

    private static Target? Find(string id) =>
        VendorGdHardware.Find(id) is { Target: var gd } profile
            ? new(id, gd.FlashKiB * 1024, gd.RamKiB * 1024, gd.Fpu != null, null)
            {
                Gd = profile
            }
            : Artery.Value.GetValueOrDefault(id);

    internal static bool Supports(ProjectManifest project)
    {
        if (project.Kind != ProjectKind.Vendor || project.Vendor is not { MdkBuildOnly: false } settings ||
            project.ToolsetId != CubeMxImportService.ToolsetId || project.ToolsetVersion != CubeMxImportService.ToolsetVersion ||
            project.CompilerId != CubeMxImportService.CompilerId)
        {
            return false;
        }
        if (VendorPyHardware.Supports(project))
        {
            return true;
        }
        if (settings.Generator == LegacyMdkService.Generator)

        {
            return settings.TargetName != null && (Stm32DownloadCatalog.FindProfile(project.DeviceId) != null || Find(project.DeviceId) != null);
        }
        return Find(project.DeviceId) is { } target && (target.Gd != null
            ? settings.Generator == "GD32 Embedded Builder" && VendorGdTarget.Find(project.DeviceId) != null
            : settings.Generator == "AT32 Work Bench");
    }

    internal static (uint Flash, uint Ram)? ArteryMemory(string id) =>
        Artery.Value.TryGetValue(id, out var target) ? (target.Flash, target.Ram) : null;

    // MDK 和链接脚本可能来自同一份旧配置。对有独立器件数据的工程再核对上限。
    internal static void CheckExport(string id, VendorBuildPlan plan)
    {
        if (id.StartsWith("PY32", StringComparison.OrdinalIgnoreCase))
        {
            VendorPyHardware.CheckExport(id, plan);
            return;
        }
        if (!id.StartsWith("AT32", StringComparison.OrdinalIgnoreCase) || !Artery.Value.TryGetValue(id, out var target))

        {
            return;
        }
        if (!plan.CpuFlags.Contains("-mcpu=cortex-m4") ||
            !target.Fpu && plan.CpuFlags.Any(f => f is "-mfloat-abi=hard" or "-mfloat-abi=softfp") ||
            plan.FlashBytes > target.Flash || plan.RamBytes > target.Ram)

        {
            throw new StudioXException("VENDOR_CONFLICT", $"导出目标的内核、浮点配置或存储容量与 {id} 不符。");
        }
    }

    internal static DebugTargetProfile? DebugTarget(DeviceDefinition device) =>
        device.OpenOcd is { TargetScript: "", Probes: [{ Id: "cmsis-dap", Transport: "swd" }] } &&
        device.ToolsetId == CubeMxImportService.ToolsetId && device.ToolsetVersion == CubeMxImportService.ToolsetVersion &&
        device.CompilerId == CubeMxImportService.CompilerId && device.Architecture == "arm" && Find(device.Id) is { } target &&
        device.FlashOrigin == 0x08000000 && device.FlashBytes == target.Flash && device.RamOrigin == 0x20000000 &&
        (target.Gd?.Target.MatchesRam(device.RamBytes) ?? (device.RamBytes == target.Ram)) && device.OpenOcd.ApplicationFlashBytes == target.Flash &&
        target.MatchesCpu(device.CpuFlags)
            ? new(device.Id, target.Gd?.Core ?? "Cortex-M4", target.Fpu) : VendorPyHardware.DebugTarget(device);

    internal static DownloadConfiguration Resolve(ProjectManifest project, VendorBuildPlan plan, string data)
        => ResolveTarget(project, plan, data) with
        {
            MappedMdkSources = plan.ExportCMake || plan.CMakeTarget != null
        };

    private static DownloadConfiguration ResolveTarget(ProjectManifest project, VendorBuildPlan plan, string data)
    {
        // 连接前重新核对物理器件、启动系列和可擦写分区，不以清单中的能力标记代替验证。
        if (plan.Startup != null)
        {
            if (LegacyMdkHardware.Restriction(project.DeviceId, plan) is { } issue)

            {
                throw new StudioXException("MDK_HARDWARE", issue);
            }
            if (project.Vendor?.Generator == LegacyMdkService.Generator && Stm32DownloadCatalog.Find(project) is { } st)
            {
                if (!LegacyMdkPartition.TryResolve(Stm32DownloadCatalog.FindProfile(project.DeviceId)!, plan, out var partition))

                {
                    throw new StudioXException("MDK_HARDWARE", "不能确认目标分区的擦除边界。");
                }
                return st with
                {
                    Partition = partition,
                    RamPools = plan.Mdk?.RamPools ?? plan.CMakeTarget!.Pools()
                };
            }
        }
        if (VendorPyHardware.Supports(project))
        {
            return VendorPyHardware.Resolve(project, plan, data);
        }
        if (!Supports(project) || Find(project.DeviceId) is not { } target)

        {
            throw new StudioXException("VENDOR_TARGET", OpenOcdService.UnavailableMessage(project));
        }
        var dap = new DebugProbeDefinition("cmsis-dap", "DAP-Link (CMSIS-DAP)", "interface/cmsis-dap.cfg", "swd", 1000);
        var definition = new OpenOcdDefinition("", [dap], target.Flash);
        var device = new DeviceDefinition(project.DeviceId, project.DeviceId, "arm", plan.FlashOrigin, plan.FlashBytes,
            plan.RamOrigin, plan.RamBytes, project.ToolsetId, project.ToolsetVersion, project.CompilerId,
            plan.CpuFlags, plan.Defines, plan.IncludeDirectories, plan.Sources, plan.LinkerScript, [], [], [], definition);
        if (DebugTarget(device) is null)

        {
            throw new StudioXException("VENDOR_TARGET", $"厂商工程的内核或存储布局与 {project.DeviceId} 硬件目录不符。");
        }
        return new(device, definition, new(dap.Id, dap.DefaultSpeedKhz), Script(target))
        {
            VendorDriver = target.Gd != null ? VendorOpenOcd.Gd32(data) : null
        };
    }

    // AT32 用随 arm.gnu 的 artery 驱动和 PID 表。两类工程均不加载工程提供的 Tcl。
    private static string Script(Target target)
    {
        var setup = target.Gd?.Setup ?? "source [find target/artery/at32f4x.cfg]";
        var identity = target.Gd?.Identity ?? VendorAtHardware.Identity(target.Device, target.Identity!.Value, target.Fpu);
        var bind = target.Gd?.RequiresBinding == true;
        // GD32F30x Rev 3.0 §1.5.2。XD 和 CL 的容量可能完全相同，首次核对料号后用三字 UID 复认。
        var board = bind ? $$"""
            proc studiox_identity {} {
                studiox_check_silicon
                set uid [format "%08x%08x%08x" [studiox_read 0x1ffff7e8] [studiox_read 0x1ffff7ec] [studiox_read 0x1ffff7f0]]
                if {$uid eq "000000000000000000000000" || $uid eq "ffffffffffffffffffffffff"} {
                    error "STUDIOX_TARGET_MISMATCH {{target.Device}} UID"
                }
                return $uid
            }
            {{VendorBoardBinding.CheckScript(target.Device)}}
            """ : "";
        return FormattableString.Invariant($$"""
            {{setup}}
            proc studiox_read {addr} {
                if {[catch {read_memory $addr 32 1} data] || [llength $data] != 1} {
                    error "STUDIOX_TARGET_READ {{target.Device}} at $addr: $data"
                }
                return [lindex $data 0]
            }
            proc studiox_match {actual expected field} {
                if {$actual != $expected} {
                    error "STUDIOX_TARGET_MISMATCH {{target.Device}} $field expected $expected got $actual"
                }
            }
            proc studiox_flash_bank {} {
                flash probe 0
                return [lindex [flash list] 0]
            }
            proc studiox_check_silicon {} {
                studiox_match [expr {([studiox_read 0xe000ed00] >> 4) & 0xfff}] 0x{{target.Gd?.Part ?? 0xc24:x3}} CPU
                {{identity}}
            }
            {{board}}
            proc studiox_check_target {} {
                {{(bind ? "studiox_check_board" : "studiox_check_silicon")}}
                array set bank [studiox_flash_bank]
                studiox_match $bank(base) 0x08000000 FlashBase
                studiox_match $bank(size) {{target.Flash}} FlashBytes
            }
            """);
    }
}
