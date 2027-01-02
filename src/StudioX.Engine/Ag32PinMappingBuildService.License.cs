namespace StudioX.Engine;

using System.Security.Cryptography;
using StudioX.Foundation;

public sealed partial class Ag32PinMappingBuildService
{
    private void CheckPrivateDirectory()
    {
        for (var directory = new DirectoryInfo(LicenseDirectory); directory is not null; directory = directory.Parent)
        {
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new StudioXException("AG32_MAPPING_LICENSE", "本机许可目录不能经过重解析点。");
            }
        }
    }

    internal async Task ValidateLicenseAsync(CancellationToken token)
    {
        _ = await ReadLicenseAsync(token);
    }

    private async Task<byte[]> ReadLicenseAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckPrivateDirectory();
        var licensePath = PathBoundary.Resolve(LicenseDirectory, "license.txt");
        if (!File.Exists(licensePath))
        {
            throw new StudioXException("AG32_MAPPING_LICENSE", "未配置 Supra 许可。请在“AG32 引脚映射”页点击“配置 Supra 许可”，导入适用于本机的厂商 license.txt。");
        }
        if (new FileInfo(licensePath).Length is <= 0 or > 64 * 1024)
        {
            throw new StudioXException("AG32_MAPPING_LICENSE", "本机 Supra 许可文件大小不合法，请重新配置 Supra 许可。");
        }
        var license = await File.ReadAllBytesAsync(licensePath, token);
        if (license.Length is <= 0 or > 64 * 1024)
        {
            throw new StudioXException("AG32_MAPPING_LICENSE", "本机 Supra 许可文件大小不合法。");
        }
        return license;
    }

    internal async Task<Ag32SupraSession> PreparePrivateRuntimeAsync(ResolvedToolset tools, CancellationToken token)
    {
        // 预检后仍重新读取，防止编译期间许可被删除或替换；有效性继续由厂商工具判定。
        var license = await ReadLicenseAsync(token);
        var workspace = new ToolWorkspace();
        try
        {
            using var lease = ToolUsageLease.ForExecutable(tools.Tool("supra"));
            var run = Directory.CreateDirectory(Path.Combine(workspace.DirectoryPath, "supra")).FullName;
            // ALTA_HOME 同时决定许可和架构库位置；只在私有临时目录组合已索引资源与用户许可。
            // 不向发行工具树写许可证，也不从本机其他 SDK 回退读取未锁定工具资源。
            foreach (var (relative, expectedHash) in tools.Manifest.Sha256.Where(pair => pair.Key.StartsWith("supra/", StringComparison.Ordinal)))
            {
                token.ThrowIfCancellationRequested();
                var source = PathBoundary.Resolve(tools.RootDirectory, relative);
                var target = PathBoundary.Resolve(run, relative["supra/".Length..]);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (OperatingSystem.IsWindows())
                {
                    await OfflineToolFiles.CopyVerifiedAsync(source, target, expectedHash, token, "AG32_MAPPING_TOOL_CHANGED");
                    continue;
                }
                await using (var input = File.OpenRead(source))
                {
                    await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        await input.CopyToAsync(output, token);
                    }
                }
                await using var copied = File.OpenRead(target);
                if (!Convert.ToHexString(await SHA256.HashDataAsync(copied, token)).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new StudioXException("AG32_MAPPING_TOOL_CHANGED", "映射资源在复制时发生变化：" + relative);
                }
            }
            var stagedLicense = PathBoundary.Resolve(run, "license/license.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(stagedLicense)!);
            await File.WriteAllBytesAsync(stagedLicense, license, token);
            return new Ag32SupraSession(workspace, tools, run);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }
}
