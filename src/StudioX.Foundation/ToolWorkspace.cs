namespace StudioX.Foundation;

using System.Diagnostics;
using System.Text;

/// <summary>工具单次运行的用户目录和临时文件。并行调用各自持有独占标记，崩溃留下的目录在下次启动时回收。</summary>
public sealed class ToolWorkspace : IDisposable
{
    private static readonly Lazy<string> DefaultData = new(() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCUStudioX"));
    private static readonly Lock Sync = new();
    private static string? configuredRoot;
    private static string? initializedRoot;
    private readonly string root;
    private readonly string name;
    private readonly FileStream lease;
    private int disposed;

    /// <summary>桌面、命令行和独立验证入口在启动首个工具之前指定应用数据目录。</summary>
    public static void Configure(string dataDirectory)
    {
        var path = Path.GetFullPath(dataDirectory);
        lock (Sync)
        {
            if (initializedRoot is not null && !HostPlatform.PathComparer.Equals(path, configuredRoot))
            {
                throw new InvalidOperationException("工具运行目录已初始化，不能在会话中切换。");
            }
            configuredRoot = path;
        }
    }

    public ToolWorkspace()
    {
        lock (Sync)
        {
            if (initializedRoot is null)
            {
                var data = configuredRoot ??= DefaultData.Value;
                if (!Path.IsPathFullyQualified(data))
                {
                    throw new StudioXException("TOOLS_DATA", "无法确定应用私有数据目录。");
                }
                Directory.CreateDirectory(data);
                if ((File.GetAttributes(data) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new StudioXException("PATH_LINK", "工具运行目录不可使用链接。");
                }
                var sessions = PathBoundary.Resolve(data, "tool-sessions");
                Directory.CreateDirectory(sessions);
                Recover(sessions);
                initializedRoot = sessions;
            }
            root = initializedRoot;
            CheckRoot(root);
        }
        name = Guid.NewGuid().ToString("N");
        DirectoryPath = PathBoundary.Resolve(root, name);
        lease = new FileStream(PathBoundary.Resolve(root, name + ".lease"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            lease.Write(Marker(name));
            SetProfilePending(false);
            Directory.CreateDirectory(DirectoryPath);
            TemporaryDirectory = Directory.CreateDirectory(Path.Combine(DirectoryPath, "tmp")).FullName;
            Directory.CreateDirectory(Path.Combine(DirectoryPath, "local"));
            Directory.CreateDirectory(Path.Combine(DirectoryPath, "roaming"));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string DirectoryPath
    {
        get;
    }
    public string TemporaryDirectory
    {
        get;
    }

    private static byte[] Marker(string id) => Encoding.ASCII.GetBytes("StudioX.Tools/1/" + id);

    // 标志随租约保存在工具不可访问的父目录。异常退出时可按会话名回收系统创建的临时配置。
    internal void SetProfilePending(bool pending)
    {
        lease.Position = Marker(name).Length;
        lease.WriteByte(pending ? (byte)1 : (byte)0);
        lease.Flush();
    }

    private static void CheckRoot(string sessions)
    {
        if (((File.GetAttributes(sessions) | File.GetAttributes(Path.GetDirectoryName(sessions)!)) & FileAttributes.ReparsePoint) != 0)
        {
            throw new StudioXException("PATH_LINK", "工具会话目录不能是重解析点。");
        }
    }

    private static void Recover(string sessions)
    {
        foreach (var path in Directory.EnumerateFiles(sessions, "*.lease"))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParseExact(id, "N", out _))
            {
                continue;
            }
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }
                using (var marker = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var expected = Marker(id);
                    if (marker.Length != expected.Length + 1)
                    {
                        continue;
                    }
                    var bytes = new byte[expected.Length];
                    marker.ReadExactly(bytes);
                    if (!bytes.AsSpan().SequenceEqual(expected) || marker.ReadByte() is not (0 or 1))
                    {
                        continue;
                    }
                    RemoveDirectory(sessions, id, marker);
                }
                File.Delete(path);
            }
            catch (IOException error)
            {
                // 另一个 IDE 正在使用，或者工具尚未完全退出，保留标记供后续回收。
                Trace.TraceInformation("保留工具运行目录 {0}，{1}", id, error.Message);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or StudioXException)
            {
                Trace.TraceWarning("无法回收工具目录 {0}，{1}", id, error.Message);
            }
        }
    }

    private static void RemoveDirectory(string sessions, string id, FileStream marker)
    {
        // 子进程可能在工作目录内产生链接。只删除本次持租约的直接子目录，拒绝根目录被替换。
        CheckRoot(sessions);
        if (OperatingSystem.IsWindows())
        {
            marker.Position = Marker(id).Length;
            if (marker.ReadByte() == 1)
            {
                WindowsOfflineTool.RemoveProfile(id);
            }
        }
        var path = PathBoundary.Resolve(sessions, id);
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }
        try
        {
            using (lease)
            {
                RemoveDirectory(root, name, lease);
            }
            File.Delete(lease.Name);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or StudioXException)
        {
            Trace.TraceWarning("保留待回收工具目录 {0}，{1}", name, error.Message);
        }
    }
}
