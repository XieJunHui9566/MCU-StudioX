namespace StudioX.Application.Tools;

using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>用器件包中的显式目标、模板及精确 SDK 建立选择；打开页面只读元数据，不扫描 SDK 或启动工具。</summary>
public sealed class EspressifProjectVersionService(PackRepository packs, ToolsetCatalog catalog)
{
    public Task<IReadOnlyList<EspressifProjectVersionChoice>> ListAsync(InstalledPack selected, string deviceId, string templateId,
        CancellationToken token = default) => Task.Run(async () =>
    {
        var device = selected.Manifest.Devices.Single(item => item.Id == deviceId);
        if (device.Espressif is not { Framework: "esp-idf" } profile)
        {
            return (IReadOnlyList<EspressifProjectVersionChoice>)[];
        }
        var choices = new List<EspressifProjectVersionChoice>();
        var catalogPacks = await packs.ListCatalogVersionsAsync(selected.Manifest.Id, token);
        foreach (var pack in catalogPacks.OrderByDescending(item => item.Manifest.Version, Comparer<string>.Create(PackVersion.Compare)))
        {
            var candidate = pack.Manifest.Devices.SingleOrDefault(item => item.Id == deviceId && item.Espressif?.Framework == "esp-idf"
                && item.Espressif.Target == profile.Target && item.Templates.Any(template => template.Id == templateId));
            if (candidate?.Espressif is not { } sdk)
            {
                continue;
            }
            if (choices.Any(item => item.SdkVersion == sdk.SdkVersion && item.ComponentVersion == candidate.ToolsetVersion))
            {
                continue;
            }
            var state = EspressifVersionState.Missing;
            var message = "可创建并锁定此版本；编译前请导入对应 .mcutoolchain，或通过“准备工程开发环境组件”安装此精确版本。";
            try
            {
                var manifestPath = PathBoundary.Resolve(catalog.RootDirectory, candidate.ToolsetId + "/" + candidate.ToolsetVersion + "/toolset.json");
                if (File.Exists(manifestPath))
                {
                    var manifest = await ReadManifestAsync(manifestPath, token);
                    if (manifest.Id != candidate.ToolsetId || manifest.Version != candidate.ToolsetVersion || manifest.CompilerId != candidate.CompilerId
                        || manifest.Host != "win-x64" || manifest.FormatVersion != 1 || manifest.Purpose != "esp-idf"
                        || EspressifSdkIdentity.DeclaredVersion(manifest) != sdk.SdkVersion)
                    {
                        throw new StudioXException("TOOLSET_INCOMPATIBLE", "组件身份或内部 SDK 版本与器件包不一致。");
                    }
                    var resolved = new ResolvedToolset(manifest, Path.GetDirectoryName(manifestPath)!, "");
                    await EspressifSdkIdentity.ValidateEntrypointsAsync(resolved, new(sdk.Framework, sdk.Target, sdk.SdkVersion), token);
                    state = catalog.IsEnabled(manifest.Id, manifest.Version) ? EspressifVersionState.Ready : EspressifVersionState.Disabled;
                    message = state == EspressifVersionState.Ready
                        ? "新工程锁定此 SDK 和组件版本。安装其他版本不会改变本工程；构建前完整校验组件。"
                        : "此精确版本已禁用，请先在“开发环境组件管理”中启用。";
                }
                else if (Directory.Exists(Path.GetDirectoryName(manifestPath)))
                {
                    state = EspressifVersionState.Invalid;
                    message = "组件目录已存在但缺少清单，请先修复此版本。";
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                state = EspressifVersionState.Invalid;
                message = error.ToString();
            }
            choices.Add(new(sdk.SdkVersion, candidate.ToolsetVersion, pack, deviceId, templateId, state, message));
        }
        // 大型 IDF 清单按组件版本只读一次。其他版本损坏不得阻止已安装版本和离线模板的选择。
        foreach (var folder in OtherVersions())
        {
            token.ThrowIfCancellationRequested();
            var version = Path.GetFileName(folder);
            if (choices.Any(item => item.ComponentVersion == version))
            {
                continue;
            }
            try
            {
                PackValidator.Version(version);
            }
            catch (StudioXException)
            {
                // 非版本名的备份和临时目录不构成可选组件。
                continue;
            }
            try
            {
                var path = PathBoundary.Resolve(catalog.RootDirectory, "espressif.idf/" + version + "/toolset.json");
                var manifest = await ReadManifestAsync(path, token);
                if (manifest.Id != "espressif.idf" || manifest.Version != version || manifest.FormatVersion != 1 ||
                    manifest.Purpose != "esp-idf" || manifest.Host != "win-x64")
                {
                    throw new StudioXException("TOOLSET_INCOMPATIBLE", "组件清单与安装目录或宿主不一致。");
                }
                var sdk = EspressifSdkIdentity.DeclaredVersion(manifest);
                PackValidator.Version(sdk);
                choices.Add(new(sdk, version, null, deviceId, templateId, EspressifVersionState.PackMissing,
                    $"组件已安装，但缺少 {deviceId} / {templateId} 对应 IDF {sdk} 的器件包。请导入匹配 .mcupack 后再选择；不能套用其他 SDK 的模板。"));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                choices.Add(new("", version, null, deviceId, templateId, EspressifVersionState.Invalid, error.ToString()));
            }
        }
        return (IReadOnlyList<EspressifProjectVersionChoice>)choices.OrderByDescending(item => item.SdkVersion.Length == 0 ? "0.0.0" : item.SdkVersion,
            Comparer<string>.Create(PackVersion.Compare)).ThenByDescending(item => item.ComponentVersion, Comparer<string>.Create(PackVersion.Compare)).ToArray();
    }, token);

    private IEnumerable<string> OtherVersions()
    {
        var root = Path.Combine(catalog.RootDirectory, "espressif.idf");
        if (!Directory.Exists(root) || (new DirectoryInfo(root).Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return [];
        }
        return Directory.EnumerateDirectories(root, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true });
    }

    private static async Task<ToolsetManifest> ReadManifestAsync(string path, CancellationToken token)
    {
        if (new FileInfo(path).Length > 32 * 1024 * 1024)
        {
            throw new StudioXException("TOOLSET_MANIFEST", "工具清单过大。");
        }
        return await JsonStore.ReadAsync<ToolsetManifest>(path, token);
    }
    public async Task EnsureSelectionAsync(EspressifProjectVersionChoice selected, CancellationToken token = default)
    {
        if (!selected.CanCreate || selected.Pack is null)
        {
            throw new StudioXException("ESPRESSIF_VERSION_SELECTION", selected.Message);
        }
        var current = (await ListAsync(selected.Pack, selected.DeviceId, selected.TemplateId, token))
            .SingleOrDefault(item => item.Pack?.Manifest.Version == selected.Pack.Manifest.Version && item.SdkVersion == selected.SdkVersion
                && item.ComponentVersion == selected.ComponentVersion);
        if (current?.CanCreate != true)
        {
            throw new StudioXException("ESPRESSIF_VERSION_SELECTION", current?.Message ?? "版本选择发生变化，请重新选择。");
        }
        if (current.Pack?.ContentHash != selected.Pack.ContentHash ||
            selected.State == EspressifVersionState.Ready && current.State != EspressifVersionState.Ready)
        {
            throw new StudioXException("ESPRESSIF_VERSION_SELECTION", "选择后器件包已变化或已安装的组件已丢失，请重新选择。如需离线创建，请明确选择未安装的版本。");
        }
    }
}
