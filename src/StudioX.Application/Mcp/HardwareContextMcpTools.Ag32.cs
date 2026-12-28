namespace StudioX.Application.Mcp;

using StudioX.Engine;

internal sealed partial class HardwareContextMcpTools
{
    private async Task<object> Ag32Async(ProjectManifest project, CancellationToken token)
    {
        var profile = Ag32DeviceCatalog.Require(project.DeviceId);
        var hardware = await Ag32SavedHardware.ReadAsync(Project, project, token).ConfigureAwait(false);
        var plan = hardware.Interconnect;
        var clock = hardware.Clocks;
        var ips = plan?.Ips ?? [];
        var links = plan?.Links ?? [];
        var manual = plan?.Manual ?? [];
        var assignments = hardware.Assignments;
        var bank = ips.SingleOrDefault(p => p.Kind == Ag32SoftIpKind.Registers);
        var map = bank?.Map ?? new Ag32AhbMap();
        var estimate = hardware.Estimate;
        var invalidPins = assignments.Any(a => a.PinNumber < 1 || a.PinNumber > profile.PinCount) ||
            assignments.GroupBy(a => a.PinNumber).Any(g => g.Count() > 1);
        return new
        {
            status = hardware.InterconnectError != null || hardware.DiagnosticCount > 0 || invalidPins ? "partial" : "saved",
            hardware.SourceSha256,
            hardware.DiagnosticCount,
            hardware.InterconnectError,
            profile.PackageName,
            profile.PinCount,
            profile.ApplicationFlashBytes,
            profile.LogicReserveBytes,
            clock = new
            {
                status = Ag32ClockPolicy.Validate(project.DeviceId, clock) != null ? "invalid" :
                    clock.SysMhz == null ? "unknown" : "configured",
                clock.HseMhz,
                clock.SysMhz,
                clock.BusMhz
            },
            pinMuxVerified = false,
            invalidPins,
            pinCountAssigned = assignments.Length,
            pins = assignments.Take(32).Select(p => new
            {
                pin = p.PinNumber,
                function = Id(p.Function),
                direction = Id(p.Direction),
                pull = Id(p.Pull),
                output = Id(p.OutputType),
                interrupt = Id(p.Interrupt)
            }),
            logicEnabled = project.Logic != null,
            generatedIpBlock = hardware.GeneratedLogicState,
            linkCount = links.Length,
            links = links.Take(16).Select(l => new
            {
                gpio = Id(l.Gpio),
                port = Id(l.Port.Name),
                l.Width,
                l.ToLogic,
                l.RegisterWrite
            }),
            manualGpioCount = manual.Length,
            manualGpio = manual.Take(12).Select(l => new { gpio = Id(l.Gpio), signal = Id(l.Signal) }),
            reservedUnits = plan?.ReservedUnits.Take(12).Select(Id),
            instanceCount = ips.Length,
            instances = ips.Take(16).Select(ip => new
            {
                name = Id(ip.Name),
                kind = ip.Kind.ToString(),
                package = Id(ip.Package?.Descriptor.Id),
                source = Id(ip.Source),
                target = Id(ip.Target),
                words = ip.WordIndices.ToArray(),
                windowOffset = ip.Settings?.WindowOffset
            }),
            ahb = bank == null ? null : new
            {
                name = Id(bank.Name),
                baseAddress = $"0x{Ag32AhbMap.BaseAddress:X8}",
                bank.LogicOnly,
                map.StatusOffset,
                interrupt = map.Interrupt < 0 ? (int?)null : map.Interrupt,
                interruptMask = $"0x{map.InterruptMask:X8}",
                words = Enumerable.Range(0, bank.Parameter).Select(slot => new
                {
                    slot,
                    map[slot].Offset,
                    access = map[slot].Access.ToString(),
                    owner = Id(ips.FirstOrDefault(ip => ip.WordIndices.Contains(slot))?.RegisterName(slot))
                })
            },
            ipEstimate = estimate == null || ips.Length == 0 ? null : new
            {
                estimate.Lut,
                estimate.M9k,
                estimate.Unknown,
                estimate.Over,
                estimate.Close,
                lutBudget = Ag32IpEstimate.LutBudget,
                m9kBudget = Ag32IpEstimate.M9kBudget,
                synthesized = false
            },
            truncated = assignments.Length > 32 || links.Length > 16 || manual.Length > 12 || ips.Length > 16 || plan?.ReservedUnits.Length > 12,
            details = "ag32_interconnect_read"
        };
    }
}
