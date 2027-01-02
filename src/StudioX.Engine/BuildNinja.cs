namespace StudioX.Engine;

using System.Runtime.Versioning;
using System.Security.Cryptography;
using StudioX.Foundation;

/// <summary>提供与锁定组件同版本、使用容器内管道的 Ninja。调用方持有工具集租约和构建访问白名单。</summary>
[SupportedOSPlatform("windows")]
internal sealed class BuildNinja : IDisposable
{
    private sealed record Image(string Version, string Resource, string Digest, long Length);
    private static readonly Lazy<Image> Ninja110 = new(() => Describe("1.10.2"));
    private static readonly Lazy<Image> Ninja112 = new(() => Describe("1.12.1"));
    private readonly FileStream lease;

    private BuildNinja(FileStream lease) => this.lease = lease;

    internal string Executable => lease.Name;
    public void Dispose() => lease.Dispose();

    internal static BuildNinja Open(string dataRoot, ResolvedToolset tools) => new(OpenImage(dataRoot, Select(tools.Manifest), "ninja.exe"));

    private static readonly Lazy<Image> EspGuard = new(() => Describe("esp-gcc", "StudioX.Engine.EspGuard"));

    internal static FileStream OpenEspGuard(string dataRoot) => OpenImage(dataRoot, EspGuard.Value, "gcc-guard.exe");

    private static FileStream OpenImage(string dataRoot, Image image, string fileName)
    {
        var root = new DirectoryInfo(Path.GetFullPath(dataRoot));
        for (var parent = root; parent is not null; parent = parent.Parent)
        {
            if (parent.Attributes != (FileAttributes)(-1) && (parent.Attributes & FileAttributes.ReparsePoint) != 0)

            {
                throw new StudioXException("PATH_LINK", "构建引擎目录不能位于链接下：" + parent.FullName);
            }
        }
        // CMake 缓存记录生成器的绝对路径。按版本和资源摘要保持地址稳定，避免每次构建重新配置。
        var relative = $"build-engines/{image.Version}-{image.Digest[..16]}";
        Directory.CreateDirectory(PathBoundary.Resolve(root.FullName, relative));
        var target = relative + "/" + fileName;
        if (!File.Exists(PathBoundary.Resolve(root.FullName, target)))

        {
            Publish(root.FullName, relative, image, target);
        }

        // 包括并发发布的胜者在内，每次使用都校验实际文件。共享读句柄一直持有至最后一个子工具退出。
        var path = PathBoundary.Resolve(root.FullName, target);
        var stream = File.OpenRead(path);
        try
        {
            WindowsFileIdentity.RequireSingleLink(stream.SafeFileHandle, path);
            if (stream.Length != image.Length || Convert.ToHexString(SHA256.HashData(stream)) != image.Digest)

            {
                throw new StudioXException("TOOL_HASH", "隔离构建引擎与内置资源不一致：" + path);
            }
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static Image Select(ToolsetManifest manifest)
    {
        if (!manifest.Executables.TryGetValue("ninja", out var path) || !manifest.Sha256.TryGetValue(path, out var hash))

        {
            throw new StudioXException("TOOL_ROLE", "组件没有已校验的 Ninja 程序。");
        }
        // 部分旧 SDK 未声明单项版本。仅对已确认的同一程序补全缺失信息，不从目录名或工程类型推断。
        var known = hash.ToUpperInvariant() switch
        {
            "CEA95D6FC4365DDE1A1B7275E6C54C83F064615796B70BC2F9323A28714CF146" => "1.10.2",
            "68865C3276D449D746CEA5065FDEC2BAF755D7813E161AB04205B0907B2629B8" => "1.12.1",
            _ => null
        };
        var version = manifest.ComponentVersions?.GetValueOrDefault("ninja") ?? known;
        if (known is not null && version != known)

        {
            throw new StudioXException("TOOL_VERSION", "组件声明的 Ninja 版本与已验证的程序不一致。");
        }
        return version switch
        {
            "1.10.2" => Ninja110.Value,
            "1.12.1" => Ninja112.Value,
            _ => throw new StudioXException("TOOL_VERSION", $"没有匹配的隔离构建引擎。Ninja 版本为 {version ?? "未声明"}。")
        };
    }

    private static Stream Resource(string name) => typeof(BuildNinja).Assembly.GetManifestResourceStream(name)
        ?? throw new StudioXException("TOOL_MISSING", "缺少内置隔离构建资源：" + name);

    private static Image Describe(string version, string? resource = null)
    {
        var name = resource ?? $"StudioX.Engine.Ninja.ninja-{version}.exe";
        using var stream = Resource(name);
        return new(version, name, Convert.ToHexString(SHA256.HashData(stream)), stream.Length);
    }

    private static void Publish(string root, string directory, Image image, string relative)
    {
        var temp = PathBoundary.Resolve(root, directory + "/" + Guid.NewGuid().ToString("N") + ".tmp");
        using var input = Resource(image.Resource);
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)

            {
                input.CopyTo(output);
            }
            var target = PathBoundary.Resolve(root, relative);
            try
            {
                File.Move(temp, target);
            }
            catch (IOException) when (File.Exists(target))
            {
                // 另一实例刚完成发布。Open 统一检查目标，绝不覆盖或信任未验证的文件。
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
