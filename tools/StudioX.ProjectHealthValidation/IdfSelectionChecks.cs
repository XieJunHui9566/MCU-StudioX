namespace StudioX.ProjectHealthValidation;

using System.Security.Cryptography;
using StudioX.Application.Health;
using StudioX.Application.Tools;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>只创建隔离目录的元数据和占位文件，不调用厂商工具。</summary>
internal static class IdfSelectionChecks
{
    internal static async Task RunAsync(string root, ProjectManifest project, ToolsetCatalog catalog, ProjectHealthService health, Action<bool, string> check)
    {
        var data = Path.Combine(Path.GetDirectoryName(root)!, "data");
        var repository = new PackRepository(Path.Combine(data, "packs"));
        var source = await JsonStore.ReadAsync<PackManifest>(Path.Combine(root, "device", "manifest.json"));
        var device = source.Devices.Single();
        foreach (var (version, sdk) in new[] { ("1.0.0", "5.5.4"), ("1.0.1", "5.5.5"), ("1.0.2", "6.1.0") })
        {
            var dir = Path.Combine(repository.RootDirectory, source.Id, version);
            var path = Path.Combine(dir, "payload", "manifest.json");
            await JsonStore.WriteAsync(path, source with
            {
                Version = version,
                Devices = [device with { ToolsetVersion = sdk, Espressif = device.Espressif! with { SdkVersion = sdk } }]
            });
            var hashes = new Dictionary<string, string> { ["manifest.json"] = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))) };
            await JsonStore.WriteAsync(Path.Combine(dir, "files.sha256.json"), hashes);
            await JsonStore.WriteAsync(Path.Combine(dir, "installation.json"), new
            {
                formatVersion = 1,
                contentHash = PackContentHash.Calculate(hashes)
            });
        }
        var first = (await repository.ListCatalogAsync()).Single(pack => pack.Manifest.Version == source.Version);
        Directory.CreateDirectory(Path.Combine(repository.RootDirectory, "unrelated.pack", "1.0.0"));
        check((await repository.ListCatalogVersionsAsync(source.Id)).Count == 3,
            "IDF version refresh reads only the chosen pack family when another pack is incomplete");
        var folder = Path.Combine(catalog.RootDirectory, project.ToolsetId);
        var kit = Path.Combine(folder, project.ToolsetVersion);
        var manifestPath = Path.Combine(kit, "toolset.json");
        var manifest = await JsonStore.ReadAsync<ToolsetManifest>(manifestPath);
        foreach (var version in new[] { "5.5.5", "6.0.1" })
        {
            var damaged = Directory.CreateDirectory(Path.Combine(folder, version));
            await File.WriteAllTextAsync(Path.Combine(damaged.FullName, "toolset.json"), "{");
        }
        await JsonStore.WriteAsync(Path.Combine(folder, "6.0.2", "toolset.json"), manifest with
        {
            Version = "6.0.2"
        });
        var service = new EspressifProjectVersionService(repository, catalog);
        Task<IReadOnlyList<EspressifProjectVersionChoice>> List() => service.ListAsync(first, project.DeviceId, project.TemplateId);
        var choices = await List();
        var ready = choices.Single(item => item.ComponentVersion == "5.5.4");
        var offline = choices.Single(item => item.ComponentVersion == "6.1.0");
        check(ready.State == EspressifVersionState.Ready && choices.Count(item => item.State == EspressifVersionState.Invalid) == 2 &&
            choices.Single(item => item.ComponentVersion == "6.0.2").State == EspressifVersionState.PackMissing,
            "broken IDF manifests with and without packs do not hide the matching SDK");
        await service.EnsureSelectionAsync(ready);
        await service.EnsureSelectionAsync(offline);
        check(offline.CanCreate && offline.State == EspressifVersionState.Missing, "explicit offline IDF selection remains available");
        var gone = new EspressifProjectVersionService(repository, new(Path.Combine(data, "empty")));
        try
        {
            await gone.EnsureSelectionAsync(ready);
            throw new InvalidOperationException("A disappearing component was silently converted to offline creation.");
        }
        catch (StudioXException error) when (error.Code == "ESPRESSIF_VERSION_SELECTION")
        {
            check(true, "losing the selected component requires a fresh choice");
        }
        var preparation = new ProjectToolPreparationService(catalog, new(catalog, repository, new(data), data));
        async Task ExpectFailure(string code, string description)
        {
            var item = (await List()).Single(choice => choice.ComponentVersion == project.ToolsetVersion);
            var report = await health.InspectAsync(root);
            var plan = await preparation.InspectAsync(root);
            check(!item.CanCreate && item.State == EspressifVersionState.Invalid &&
                !report.CanBuild && report.Checks.Any(entry => entry.Code == code && entry.State == HealthState.Error) &&
                plan.Requirements.Single(row => row.Id == project.ToolsetId).State == ProjectToolState.RepairNeeded, description);
        }
        foreach (var role in new[] { "git", "gcc-esp32s3" })
        {
            var roles = new Dictionary<string, string>(manifest.Executables);
            roles.Remove(role);
            await JsonStore.WriteAsync(manifestPath, manifest with
            {
                Executables = roles
            });
            await ExpectFailure("TOOL_ROLE", "creation, preflight and preparation reject missing " + role);
        }
        await JsonStore.WriteAsync(manifestPath, manifest);
        var sdkVersion = Path.Combine(kit, "sdk", "version.txt");
        await File.WriteAllTextAsync(sdkVersion, "5.5.5");
        await ExpectFailure("ESPRESSIF_SDK_VERSION", "all IDF entry checks read the installed version rather than trusting the folder");
        await File.WriteAllTextAsync(sdkVersion, project.Espressif!.SdkVersion);
        File.Move(Path.Combine(kit, "sdk/components/soc/esp32s3/include/soc/soc_caps.h"), Path.Combine(data, "soc_caps.h"));
        await ExpectFailure("ESPRESSIF_SDK_TARGET", "all IDF entry checks detect a missing indexed target header");
    }
}
