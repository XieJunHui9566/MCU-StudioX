namespace StudioX.EspressifValidation;

using StudioX.Application;
using StudioX.Application.Tools;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>在独立目录验证默认版本、主动选择和创建后的实际锁定信息。不运行编译器或下载工具。</summary>
internal static class EspressifCreationChecks
{
    internal static async Task RunAsync(string runtime, string installedPacks, string output)
    {
        if (Path.Exists(output))
        {
            throw new IOException("Use a new directory.");
        }
        var data = Path.Combine(output, "data");
        ToolWorkspace.Configure(data);
        await using var workbench = new WorkbenchService(runtime, data);
        var repository = new PackRepository(installedPacks);
        var service = new EspressifProjectVersionService(repository, workbench.Toolsets);
        var latest = PackCatalogPolicy.SelectLatestVersions(await repository.ListCatalogAsync());
        var inspector = new ProjectDirectoryInspector(workbench.CubeMx);
        var count = 0;
        foreach (var current in latest)

        {
            foreach (var device in current.Manifest.Devices.Where(d => d.Espressif?.Framework == "esp-idf"))

            {
                foreach (var template in device.Templates.Where(t => t.EspressifExample is not null))
                {
                    var versions = await service.ListAsync(current, device.Id, template.Id);
                    var selected = EspressifProjectVersionChoice.ChooseInitial(versions, current, device.Id, template.Id, null);
                    if (selected?.Pack is not { } pack)
                    {
                        Require(!versions.Any(c => c.State == EspressifVersionState.Ready), "missed a ready SDK");
                        continue;
                    }
                    Require(selected.State == EspressifVersionState.Ready && selected.Matches(pack, device.Id, template.Id), "wrong default");
                    if (count == 0)
                    {
                        CheckSelection(selected);
                    }
                    await service.EnsureSelectionAsync(selected);

                    var name = "固件 " + (++count);
                    var root = Path.Combine(output, "中文 目录", name);
                    var project = await workbench.Projects.CreateAsync(pack, device.Id, template.Id, name, root);
                    var reopened = (await inspector.InspectAsync(root)).Existing;
                    Require(reopened == project && project.Name == name && project.PackVersion == pack.Manifest.Version &&
                        project.PackContentHash == pack.ContentHash && project.ToolsetVersion == selected.ComponentVersion &&
                        project.Espressif?.SdkVersion == selected.SdkVersion && project.Espressif.Target == device.Espressif!.Target &&
                        project.EntryFile != null && File.Exists(PathBoundary.Resolve(root, project.EntryFile)), "mismatched project");
                    var cmake = await File.ReadAllTextAsync(Path.Combine(root, "CMakeLists.txt"));
                    Require(cmake.Contains($"project({ProjectName.BuildIdentifier(name)})", StringComparison.Ordinal) &&
                        cmake.Contains($"set(IDF_TARGET \"{device.Espressif!.Target}\"", StringComparison.Ordinal), "wrong scaffold");
                    Console.WriteLine($"PASS {device.Id} {template.Id} catalog {current.Manifest.Version} -> {project.PackVersion} / IDF {selected.SdkVersion}");
                }
            }
        }
        Require(count > 0, "at least one installed matching SDK and example template required");
    }

    private static void CheckSelection(EspressifProjectVersionChoice ready)
    {
        var original = ready.Pack!;
        var newer = original with
        {
            Manifest = original.Manifest with
            {
                Version = "99.0.0"
            }
        };
        var missing = ready with
        {
            Pack = newer,
            SdkVersion = "99.0.0",
            ComponentVersion = "99.0.0",
            State = EspressifVersionState.Missing
        };
        var disabled = missing with
        {
            State = EspressifVersionState.Disabled
        };
        var invalid = missing with
        {
            State = EspressifVersionState.Invalid
        };
        var packMissing = missing with
        {
            Pack = null,
            State = EspressifVersionState.PackMissing
        };
        EspressifProjectVersionChoice? Select(EspressifProjectVersionChoice[] versions, EspressifProjectVersionChoice? prior = null) =>
            EspressifProjectVersionChoice.ChooseInitial(versions, newer, ready.DeviceId, ready.TemplateId, prior);

        Require(Select([missing, ready]) == ready && !ready.Matches(newer, ready.DeviceId, ready.TemplateId), "latest missing");
        Require(Select([disabled, ready]) == ready && Select([invalid, ready]) == ready, "broken default");
        Require(Select([missing, ready], missing) == missing && missing.CanCreate, "explicit offline choice");
        Require(Select([disabled, ready], missing) == disabled && !disabled.CanCreate, "explicit version disabled");
        Require(Select([packMissing, ready], missing) == packMissing && !packMissing.CanCreate, "explicit pack removed");
        Require(Select([ready], missing) is null && Select([missing]) is null, "implicit version substitution");
        Require(Select([missing, ready], missing with
        {
            TemplateId = "other"
        }) == missing, "template change");
        Require(Select([missing, ready], missing with
        {
            DeviceId = "other"
        }) == ready, "other device");
        Require(Select([missing, ready], missing with { Pack = newer with { ContentHash = "stale" } }) is null, "pack changed");
        Console.WriteLine("PASS ESP-IDF default, explicit selection, missing, disabled and stale pack");
    }

    private static void Require(bool passed, string check)
    {
        if (!passed)
        {
            throw new InvalidOperationException(check);
        }
    }
}
