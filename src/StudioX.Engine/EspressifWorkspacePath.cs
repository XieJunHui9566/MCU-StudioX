namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using StudioX.Foundation;

/// <summary>构建、健康检查和代码分析只认当前工程自己的 IDF 执行目录。计算路径不创建缓存。</summary>
public static class EspressifWorkspacePath
{
    // 只有执行目录与发布目录隔离时，健康检查才允许在带有外来缓存的工程上直接构建。
    public static bool UsesPrivateBuild(ProjectManifest project) => OperatingSystem.IsWindows() && project.Espressif is not null;

    public static string Project(string dataDirectory, string root)
    {
        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..20];
        return PathBoundary.Resolve(dataDirectory, $"esp/{key}/project");
    }
}
