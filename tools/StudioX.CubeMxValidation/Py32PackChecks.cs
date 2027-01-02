using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;
using StudioX.Packages;

internal static class Py32PackChecks
{
    private const string Marking = "PY32F030F28P6TU";
    private const string Model = "PY32F030F28P6";
    private const string Identity = "4142434445464748aabbccdd00000078";
    private const string SecondIdentity = "4142434445464748aabbccde00000078";

    // 仅在隔离副本中实编。直接写入合成芯片绑定，只准备下载快照和调试命令，绝不启动探针或驱动。
    internal static async Task<int> RunAsync(string runtime, string data, string output, string original)
    {
        output = Path.GetFullPath(output);
        original = Path.GetFullPath(original);
        if (Path.Exists(output) || new[] { original, data, runtime }.Any(path => output.StartsWith(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar, HostPlatform.PathComparison)))

        {
            throw new InvalidOperationException("Use a fresh output directory outside the project, runtime and user data.");
        }

        var project = await ProjectService.ReadAsync(original);
        if (project is not { Kind: ProjectKind.Pack, PackId: "puya.py32f030", DeviceId: "PY32F030x8" })

        {
            throw new InvalidDataException("Expected the native PY32F030x8 RS485 project.");
        }
        var inputs = await ProjectSourceSnapshot.HashAsync(original, false, default);
        var root = Path.Combine(output, "project");
        var testData = Directory.CreateDirectory(Path.Combine(output, "data")).FullName;
        ToolWorkspace.Configure(testData);
        await ProjectSourceSnapshot.CopyAsync(original, root, default);
        Directory.CreateDirectory(Path.Combine(root, ".studiox"));
        foreach (var name in new[] { "project.json", "toolchain.lock.json", "development-components.lock.json" })
        {
            var relative = ".studiox/" + name;
            File.Copy(PathBoundary.Resolve(original, relative), PathBoundary.Resolve(root, relative));
        }
        await CheckGroupsAsync(data, project.PackVersion);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), testData);
        var builds = new BuildService(catalog, userDataDirectory: testData);
        var build = await builds.BuildAsync(root);
        await File.WriteAllTextAsync(Path.Combine(output, "build.log"), build.Log);
        if (!build.Success)
        {
            throw new InvalidDataException(build.Log);
        }
        await builds.RequireCurrentArtifactsAsync(root, project, build);
        if (inputs != await ProjectSourceSnapshot.HashAsync(root, false, default) ||
            inputs != await ProjectSourceSnapshot.HashAsync(original, false, default))

        {
            throw new InvalidDataException("Source changed during isolated build.");
        }

        var downloads = new OpenOcdService(catalog);
        var before = await downloads.ConfigurationAsync(root);
        if (before is not { Device.Id: "PY32F030x8", NeedsBoardBinding: true, Options.ProbeId: "cmsis-dap" })

        {
            throw new InvalidDataException("A wildcard must offer CMSIS-DAP without selecting a physical part.");
        }
        await RejectAsync("PY32_BINDING", () => downloads.PreviewAsync(root, before.Options));
        var binding = new VendorBoardBinding(testData, root, project.DeviceId);
        foreach (var wrong in new[] { project.DeviceId, "PY32F030F26P6", "PY32F003F18P6", Model + "-E", Marking + "TU", Marking + "TR" })

        {
            await RejectAsync("PY32_MARKING", () => binding.BindAsync(wrong, Identity, default));
        }
        var fingerprint = await binding.BindAsync(Marking, Identity, default);
        await RejectAsync("PY32_ID_CONFLICT", () => binding.BindAsync("PY32F030F18P6", Identity, default));
        var bound = await downloads.ConfigurationAsync(root);
        if (bound is not { Device.Id: Model, BoundBoardModel: Model, NeedsBoardBinding: false } ||
            bound.BoundBoard != fingerprint[..12] || !bound.BoardModels.SequenceEqual(before.BoardModels))

        {
            throw new InvalidDataException("The confirmed marking was not resolved to its exact device.");
        }
        await RejectAsync("PY32_BINDING", () => downloads.PreviewAsync(root, before.Options));
        await downloads.SaveOptionsAsync(root, new("cmsis-dap", 1000));
        var saved = await downloads.ConfigurationAsync(root);
        if (saved?.Options != bound.Options || saved.Device.Id != Model ||
            (await File.ReadAllTextAsync(Path.Combine(root, ".studiox", "download.json"))).Contains(fingerprint))

        {
            throw new InvalidDataException("Saving probe settings leaked or lost the user-local binding.");
        }

        // 只复制已核验的驱动组件，不沿用真实板卡绑定、调试配置或用户缓存。
        var source = VendorOpenOcd.Py32(data);
        var driver = VendorOpenOcd.Py32(testData);
        using (source.Acquire())
        {
            var bin = Directory.CreateDirectory(Path.GetDirectoryName(driver.Executable)!).FullName;
            foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(source.Executable)!))

            {
                File.Copy(file, Path.Combine(bin, Path.GetFileName(file)));
            }
        }
        var preview = await downloads.PreviewAsync(root, bound.Options);
        var snapshot = await downloads.PrepareAsync(root, bound.Options);
        var debug = await HardwareDebugPreparer.PrepareAsync(root, downloads);
        var plan = OpenOcdDebugPlanner.Create(root, debug.Configuration, debug.Tools, debug.Elf);
        foreach (var config in new[] { preview.Configuration, snapshot.Configuration, debug.Configuration })
        {
            // 实物有 64 KiB，站号记录占用最后 4 KiB。镜像边界不能替代硬件容量核对。
            if (config.Device.Id != Model || config.Device.FlashBytes != 64 * 1024 ||
                config.ImageDevice.FlashOrigin != 0x08000000 || config.ImageDevice.FlashBytes != 60 * 1024 ||
                config.BoundBoard != fingerprint[..12])

            {
                throw new InvalidDataException("Physical capacity, application partition or board binding lost.");
            }
        }
        if (preview.Format != "elf" || snapshot.Images.Single().Preview is not { Format: "elf", Address: 0x08000000 } image ||
            image.Sha256 != preview.Sha256 || debug.ElfSha256 != preview.Sha256 || snapshot.ImageByteCount != debug.ImageByteCount ||
            !snapshot.Arguments[^1].StartsWith("init; studiox_check_board; ", StringComparison.Ordinal) ||
            plan.OpenOcd != driver.Executable || !plan.OpenOcdArguments.Contains("init; studiox_check_board"))

        {
            throw new InvalidDataException("Download and debug must use one checked ELF and the bound chip.");
        }

        await binding.BindAsync(Marking, SecondIdentity, default);
        await RejectAsync("PY32_BINDING", () => downloads.PreviewAsync(root, bound.Options));
        await binding.BindAsync(Marking, Identity, default);
        await downloads.PreviewAsync(root, bound.Options);
        var map = Path.Combine(root, ".build", "firmware.map");
        var guard = snapshot.BuildGuard ?? throw new InvalidOperationException("Missing pre-launch guard.");
        using (await guard.AcquireAsync(root, snapshot.Image, null, default))
        {
        }
        using (await debug.BuildGuard!.AcquireAsync(root, debug.Elf, null, default))
        {
        }
        var text = await File.ReadAllTextAsync(map);
        var flash = File.ReadLines(map).Single(line => line.StartsWith("FLASH ", StringComparison.Ordinal) &&
            line.Contains("0x0000f000", StringComparison.OrdinalIgnoreCase));
        var enlarged = flash.Replace("0x0000f000", "0x00010000", StringComparison.OrdinalIgnoreCase);
        await File.WriteAllTextAsync(map, text.Replace(flash, enlarged, StringComparison.Ordinal));
        await RejectAsync("PY32_LAYOUT", () => downloads.PreviewAsync(root, bound.Options));
        await RejectAsync("IMPORTED_BUILD_STALE", () => guard.AcquireAsync(root, snapshot.Image, null, default));
        await RejectAsync("IMPORTED_BUILD_STALE", () => debug.BuildGuard.AcquireAsync(root, debug.Elf, null, default));

        async Task RebuildAsync(string name, bool relink)
        {
            var report = await builds.BuildAsync(root);
            await File.WriteAllTextAsync(Path.Combine(output, name + ".log"), report.Log);
            if (!report.Success || report.Log.Contains("Linking C executable firmware.elf") != relink ||
                (await downloads.PreviewAsync(root, bound.Options)).Configuration.ImageDevice.FlashBytes != 60 * 1024)

            {
                throw new InvalidDataException("Unexpected link reuse or application range: " + name);
            }
        }
        await RebuildAsync("replaced-map", true);
        File.Delete(map);
        await RebuildAsync("missing-map", true);
        await RebuildAsync("incremental", false);
        if (inputs != await ProjectSourceSnapshot.HashAsync(original, false, default))

        {
            throw new InvalidDataException("Original files changed.");
        }
        Console.WriteLine($"PASS {Marking} native pack: 64 KiB chip, 60 KiB application, {debug.ImageByteCount} bytes, ELF {preview.Sha256}");
        Console.WriteLine("PASS offline binding, UID swap, stale options, download/debug plans, MAP, pre-launch guards and relink recovery.");
        return 0;
    }

    private static async Task CheckGroupsAsync(string data, string version)
    {
        var expected = new Dictionary<string, int>
        {
            ["PY32F003x6"] = 12,
            ["PY32F003x8"] = 12,
            ["PY32F030x6"] = 9,
            ["PY32F030x7"] = 3,
            ["PY32F030x8"] = 12,
            ["PY32F031x8"] = 11
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (series, supported) in new[] { ("003", "68"), ("030", "678"), ("031", "8") })
        {
            var id = "puya.py32f" + series;
            var pack = await JsonStore.ReadAsync<PackManifest>(PathBoundary.Resolve(data, $"packs/{id}/{version}/payload/manifest.json"), default);
            if (pack.Id != id || pack.Version != version)
            {
                throw new InvalidDataException("Unexpected pack " + id);
            }
            foreach (var density in series == "031" ? supported : "4" + supported)
            {
                var device = pack.Devices.Single(d => d.Id == $"PY32F{series}x{density}");
                var config = OpenOcdService.ResolvePackConfiguration(id, device);
                if (density == '4' ? config is not null : config?.Options.ProbeId != "cmsis-dap")

                {
                    throw new InvalidDataException("Unexpected download profile for " + device.Id);
                }
                if (config == null)
                {
                    continue;
                }
                var choices = config.BoardModels;
                if (choices.Count != expected[device.Id] || !choices.SequenceEqual(choices.Order(StringComparer.Ordinal)))

                {
                    throw new InvalidDataException("Unexpected choices for " + device.Id);
                }
                foreach (var choice in choices)
                {
                    if (!seen.Add(choice) || VendorPyHardware.CapacityGroup(choice) != device.Id ||
                        VendorBoardBinding.ModelsFor(choice + "TR") is not [var only] || only != choice)

                    {
                        throw new InvalidDataException("Ambiguous target " + choice);
                    }
                }
                if (!config.NeedsBoardBinding || OpenOcdService.ResolvePackConfiguration("other", device) != null ||
                    OpenOcdService.ResolvePackConfiguration(id, device with
                    {
                        RamBytes = 2048
                    }) != null ||
                    OpenOcdService.ResolvePackConfiguration(id, device with
                    {
                        Defines = ["PY32F030x4"]
                    }) != null ||
                    OpenOcdService.ResolvePackConfiguration(id, device with
                    {
                        OpenOcd = config.OpenOcd
                    }) != null)

                {
                    throw new InvalidDataException("Invalid native package identity accepted for " + device.Id);
                }
            }
        }
        if (seen.Count != 59 || VendorBoardBinding.ModelsFor(Marking) is not [Model] ||
            VendorBoardBinding.ModelsFor(Model + "-E").Length != 0 ||
            VendorBoardBinding.ModelsFor("GD32F303ZG") is not ["GD32F303ZGT6"])

        {
            throw new InvalidDataException("Target menu changed part identity.");
        }
        Console.WriteLine("PASS PY32F003/F030/F031 six native density groups, 59 targets, exact models and GD32 Dname; F003/F030 x4 blocked.");
    }

    private static async Task RejectAsync(string code, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (StudioXException ex) when (ex.Code == code)
        {
            return;
        }
        throw new InvalidOperationException("Expected rejection: " + code);
    }
}
