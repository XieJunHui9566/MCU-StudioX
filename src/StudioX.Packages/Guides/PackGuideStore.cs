namespace StudioX.Packages;

using System.Text;
using StudioX.Foundation;

/// <summary>指南只与核对过身份、索引和清单的版本一起使用。SDK 与已有工程的指纹不包含此派生文件。</summary>
public static class PackGuideStore
{
    public static async Task<string?> ReadAsync(PackRepository repository, string id, string version, string hash,
        string deviceId, string templateId, CancellationToken token = default)
    {
        var directory = Locate(repository.RootDirectory, id, version);
        if (!Directory.Exists(directory))
        {
            return null;
        }
        var (pack, _) = await PackRepository.ReadCatalogEntryAsync(directory, token).ConfigureAwait(false);
        if (pack.Manifest.Id != id || pack.Manifest.Version != version ||
            !pack.ContentHash.Equals(hash, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (pack.Manifest.Devices.Any(d => d?.Templates is not { Count: > 0 } || d.Templates.Any(t => t?.Id is null)))

        {
            return null;
        }
        var device = pack.Manifest.Devices.SingleOrDefault(d => d.Id == deviceId);
        if (device is null)
        {
            return null;
        }
        var available = templateId switch
        {
            ZephyrDeviceCatalog.TemplateId => ZephyrDeviceCatalog.ForDevice(device) is not null,
            "arduino-sketch" when device.Espressif?.Framework == "esp-idf" => true,
            _ => device.Templates.Count(t => t.Id == templateId) == 1
        };
        if (!available)
        {
            return null;
        }
        var guide = PackProgrammingGuide.Create(pack.Manifest);
        return await SelectAsync(directory, guide, deviceId, templateId, token).ConfigureAwait(false);
    }

    public static async Task<string?> ReadAsync(ZephyrPackRepository repository, string id, string version,
        string hash, string boardId, string templateId, CancellationToken token = default)
    {
        var directory = Locate(repository.RootDirectory, id, version);
        if (!Directory.Exists(directory))
        {
            return null;
        }
        var (pack, _) = await ZephyrPackRepository.ReadCatalogEntryAsync(directory, token).ConfigureAwait(false);
        if (pack.Manifest.Id != id || pack.Manifest.Version != version ||
            !pack.ContentHash.Equals(hash, StringComparison.OrdinalIgnoreCase) ||
            !pack.Manifest.Boards.Any(b => b.Id == boardId && b.Templates.Any(t => t.Id == templateId)))

        {
            return null;
        }
        var guide = PackProgrammingGuide.Create(pack.Manifest);
        return await SelectAsync(directory, guide, boardId, templateId, token).ConfigureAwait(false);
    }

    private static string Locate(string root, string id, string version)
    {
        PackValidator.Token(id);
        PackValidator.Version(version);
        PackFileTree.RejectLinkedAncestors(root);
        return PathBoundary.Resolve(root, $"{id}/{version}");
    }

    internal static async Task EnsureAsync(string directory, PackProgrammingGuide guide, CancellationToken token)
    {
        // 旧包首次使用时补齐。临时文件只在版本目录内创建，不覆盖已有文件，也不跟随链接写入。
        var path = PathBoundary.Resolve(directory, PackProgrammingGuide.FileName);
        if (File.Exists(path))
        {
            return;
        }
        var temp = PathBoundary.Resolve(directory, $".guide-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous))

            {
                await output.WriteAsync(Encoding.UTF8.GetBytes(guide.Render()), token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            try
            {
                File.Move(temp, path);
            }
            catch (IOException) when (File.Exists(path))
            { /* 另一会话已完成，读取时仍校验全文。 */
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static async Task<string?> SelectAsync(string directory, PackProgrammingGuide guide,
        string deviceId, string templateId, CancellationToken token)
    {
        await EnsureAsync(directory, guide, token).ConfigureAwait(false);
        var path = PathBoundary.Resolve(directory, PackProgrammingGuide.FileName);
        var bytes = await BoundedFile.ReadAllBytesAsync(path, PackProgrammingGuide.MaxBytes,
            "PACK_GUIDE_SIZE", token).ConfigureAwait(false);
        return guide.Select(Encoding.UTF8.GetString(bytes), deviceId, templateId);
    }
}
