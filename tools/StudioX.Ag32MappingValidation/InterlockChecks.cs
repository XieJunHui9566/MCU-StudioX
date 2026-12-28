using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

internal static class InterlockChecks
{
    internal static async Task ConfigureAsync(ToolsetCatalog catalog, Ag32PinPlanService planner, Ag32PinPlanSnapshot snap,
        string root, int channels)
    {
        var ips = Ag32PinPlanService.InterlockExample(channels);
        var monitor = Ag32PinPlanService.PreviewSoftIp(snap, [], [ips[0] with { Target = "gpio" }]);
        OpenIpChecks.Check(monitor.Links.Single().Port.Name == ips[0].Output, "pad synchronizer can feed MCU GPIO");
        var route = ips.Single(p => p.Name == "route");
        var guard = ips.Single(p => p.Name == "guard");
        var preview = Ag32PinPlanService.PreviewSoftIp(snap, [], ips);
        OpenIpChecks.Check(preview.Links.Length == 0 && !preview.Header.Contains("SX_route_Sample_selects") &&
            preview.Header.Contains("SX_guard_Sample_fault") && preview.Header.Contains("SX_route_Sample_blocked") &&
            preview.Estimate is { M9k: 0, Over: false, Unknown: 0 }, "physical outputs and status accessors");
        var mixed = route with
        {
            Settings = route.Settings! with
            {
                Sources = route.Settings.Sources.SetItem(0, "MCU"),
                Targets = route.Settings.Targets.SetItem(1, "gpio")
            }
        };
        var hybrid = Ag32PinPlanService.PreviewSoftIp(snap, [], [.. ips.Select(ip => ip == route ? mixed : ip)]);
        OpenIpChecks.Check(hybrid.Links.Length == 2 && hybrid.Links.Sum(l => l.Width) == channels + 3 &&
            hybrid.Header.Contains("SX_route_Sample_tx") && hybrid.Header.Contains("SX_route_Drive_channel"),
            "one module can use GPIO, status, local signals and pads together");
        Console.WriteLine($"ESTIMATE {preview.Estimate}");
        await planner.ApplyInterconnectAsync(root, snap, [], ips: ips);
        var wired = await planner.ReadAsync(root);
        var available = new Queue<int>(wired.Pins.Where(p => p.CanAssign && (p.Number == 2 || p.Number >= 10))
            .Select(p => p.Number).Order());
        var pads = wired.VerilogPorts.Where(p => p.Name.StartsWith("ip_", StringComparison.Ordinal))
            .OrderBy(p => p.Direction == "INPUT")
            .Select(p => new Ag32PinAssignment(p.Name, available.Dequeue(), p.Direction)).ToArray();
        OpenIpChecks.Check(pads.Length == channels + 9 && pads.Count(p => p.Direction == "INPUT") == 5, "pad count");
        await planner.ApplyAsync(root, wired, pads, wired.Clocks);
        var saved = await planner.ReadAsync(root);
        OpenIpChecks.Check(saved.CanEdit && saved.Interconnect!.Ips.SequenceEqual(ips) && !saved.Interconnect.NeedsIpRefresh,
            "physical pins and snapshots roundtrip");
        var reduced = route with
        {
            Settings = route.Settings with
            {
                Values = route.Settings.Values.SetItem(0, 2)
            }
        };
        try
        {
            Ag32PinPlanService.PreviewSoftIp(saved, [], [.. ips.Select(ip => ip == route ? reduced : ip)]);
            throw new InvalidOperationException("Bound pins lost when reducing channel count");
        }
        catch (StudioXException ex) when (ex.Message.Contains("ip_route_selects_pad"))
        {
        }
        OpenIpChecks.Check(guard.Settings!.Targets.Count(t => t == "pads") == 2, "two interlocked outputs");

        var main = Path.Combine(root, "src/main.c");
        var source = await File.ReadAllTextAsync(main);
        await File.WriteAllTextAsync(main, source[..source.IndexOf("int main(void)", StringComparison.Ordinal)] + """
            _Static_assert(SX_bus_WORD == 1u, "command slot");
            _Static_assert(SX_route_WIDTH_selects == SX_route_PARAM_CHANNELS, "chip selects");
            volatile uint32_t flags;
            int main(void)
            {
                while (1)
                {
                    flags = SX_guard_Sample_fault() | (SX_route_Sample_blocked() << 1);
                }
            }
            """);
        var bench = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures/interlock.v"));
        await File.WriteAllTextAsync(Path.Combine(root, "sim/tb_user_logic.v"), (channels == 8 ? "`define EIGHT\n" : "") + bench);
        var engine = new HdlSimulationEngine(catalog);
        var options = (await engine.ReadSettingsAsync(root)) with
        {
            TestbenchTop = "tb_interlock",
            DurationNanoseconds = 20000,
            WaveformSignals = ["stops", "a", "b", "cs", "sck", "mosi", "rd", "err"]
        };
        await engine.SaveSettingsAsync(root, options);
        var sim = await engine.RunAsync(root, options);
        OpenIpChecks.Check(!sim.ReachedTimeLimit && (await File.ReadAllTextAsync(sim.LogPath)).Contains("INTERLOCK_OK"),
            "interlock, dead time, stop response, rearm, SPI frame lock, loopback and abort");
    }
}
