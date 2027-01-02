namespace StudioX.Updater;

using System.Security.Cryptography;
using StudioX.Foundation;

internal static class UpdateFiles
{
    internal const string Index = "release-files.sha256.json";
    internal const string Release = "release.json";
    internal const string Pending = ".studiox-update/pending.json";
    internal const int MaxIndex = 160 * 1024 * 1024;
    internal const int MaxFile = 64 * 1024 * 1024;
    internal static readonly (string Prefix, string Entry)[] Hosts =
        [("", "MCU StudioX"), ("runtime/mcp-host/", "StudioX.Cli"), ("runtime/plugin-host/", "StudioX.PluginHost")];
    internal static readonly string[] Documents =
        ["INSTALLER.md", "ARCHITECTURE.md", "GIT-TERMINAL.md", "CUBEMX_IMPORT.md", "VENDOR_PROJECTS.md",
         "SOURCE_REGISTRATION.md", "PROJECT_HEALTH.md", "ESPRESSIF_SUPPORT.md", "AG32_LOGIC_MODE.md", "PY32.md",
         "AI_AGENT.md", "EDITOR_WORKSPACE.md", "REMOTE_PACKS.md", "DEBUGGING.md", "DOWNLOAD.md",
         "OPENOCD-PLOT.md", "WORKBENCH_UI.md", "TOOLCHAIN_ISOLATION.md"];
    private static readonly HashSet<string> Allowed = BuildAllowed();

    private static HashSet<string> BuildAllowed()
    {
        HashSet<string> paths = new(StringComparer.Ordinal) { Release };
        foreach (var name in Documents)
        {
            paths.Add("docs/" + name);
        }
        foreach (var (prefix, entry) in Hosts)
        {
            paths.Add(prefix + entry + ".dll");
            foreach (var name in new[] { "Foundation", "Packages", "Extensions", "Extensions.Abstractions", "Engine", "Application", "Devices" })

            {
                paths.Add(prefix + "StudioX." + name + ".dll");
            }
        }
        return paths;
    }

    internal static bool CanReplace(string path) => Allowed.Contains(path);

    // 独立根目录及所有父目录都不得经目录联接重定向。根下路径还要按组件边界逐段核对。
    internal static string Root(string directory)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Path.IsPathFullyQualified(directory) || path.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetDirectoryName(path) == null)

        {
            throw new IOException("请使用本机绝对目录。");
        }
        for (var current = new DirectoryInfo(path); current != null; current = current.Parent)

        {
            if (!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint))

            {
                throw new IOException($"目录缺失或包含链接。{current.FullName}");
            }
        }
        return path;
    }

    internal static string At(string root, string name) => PathBoundary.Resolve(root, name);

    internal static byte[] Read(string path, int limit = MaxFile)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > limit)
        {
            throw new InvalidDataException($"文件超过更新限制。{path}");
        }
        var buffer = new byte[checked((int)input.Length)];
        input.ReadExactly(buffer);
        return buffer;
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static void RequireHash(string path, string expected)
    {
        if (HashFile(path) != expected)
        {
            throw new InvalidDataException($"文件与预期版本不符。{path}");
        }
    }

    internal static void WriteNew(string path, byte[] bytes)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes);
        output.Flush(flushToDisk: true);
    }
}
