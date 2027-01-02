namespace StudioX.Engine.Pic;

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using StudioX.Foundation;

/// <summary>为 XC8 的 Clang 提供不需要读取组件上级目录的临时绝对路径。</summary>
[SupportedOSPlatform("windows")]
internal sealed class PicToolDrive : IDisposable
{
    private const uint NoBroadcast = 8, Remove = 2, Exact = 4, RawTarget = 1;
    private readonly string target;
    private string? name;

    internal PicToolDrive(string root, CancellationToken token)
    {
        // GetLongPathNameW 会查询盘符以下的上级目录，即使传入的已经是长文件名。
        // 只映射已持有租约的本机工具版本，不向磁盘根或安装目录添加任何权限。
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)

        {
            throw new StudioXException("PIC_DRIVE", "XC8 组件必须安装在本机固定磁盘。");
        }
        target = @"\??\" + path;
        using var gate = Lock();
        try
        {
            var drives = GetLogicalDrives();
            if (drives == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            using var disconnected = Registry.CurrentUser.OpenSubKey("Network");
            for (var letter = 'Z'; letter >= 'D'; --letter)
            {
                token.ThrowIfCancellationRequested();
                if ((drives & (1u << (letter - 'A'))) != 0)
                {
                    continue;
                }
                using var saved = disconnected?.OpenSubKey(letter.ToString());
                if (saved is not null)
                {
                    continue;
                }
                var candidate = letter + ":";
                if (Query(candidate) is not null)
                {
                    continue;
                }
                if (!DefineDosDevice(NoBroadcast | RawTarget, candidate, target))

                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "无法创建 XC8 临时组件路径。");
                }
                name = candidate;
                try
                {
                    if (!string.Equals(Query(name), target, StringComparison.Ordinal) ||
                        WindowsFileIdentity.Read(name + @"\") != WindowsFileIdentity.Read(path))

                    {
                        throw new StudioXException("PIC_DRIVE", "无法确认 XC8 临时路径对应的组件身份。");
                    }
                    Root = name + @"\";
                    return;
                }
                catch
                {
                    Release();
                    throw;
                }
            }
            throw new StudioXException("PIC_DRIVE", "XC8 隔离编译需要一个临时可用的盘符。");
        }
        finally
        {
            gate.ReleaseMutex();
        }
    }

    internal string Root
    {
        get;
    }

    private static Mutex Lock()
    {
        var mutex = new Mutex(false, @"Local\StudioX.Pic.Xc8Path");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
            {
                mutex.Dispose();
                throw new StudioXException("PIC_DRIVE", "获取 XC8 临时路径锁超时。");
            }
        }
        catch (AbandonedMutexException)
        { /* 已取得互斥量，重新检查实际映射。 */
        }
        return mutex;
    }

    private static string? Query(string device)
    {
        var buffer = new StringBuilder(32768);
        if (QueryDosDevice(device, buffer, (uint)buffer.Capacity) != 0)
        {
            return buffer.ToString();
        }
        var error = Marshal.GetLastPInvokeError();
        if (error == 2)
        {
            return null;
        }
        throw new Win32Exception(error, "无法检查 XC8 临时路径。");
    }

    private void Release()
    {
        if (name is null)
        {
            return;
        }
        // 不按盘符盲删，必须是同一会话中本次创建的精确目标。
        if (!string.Equals(Query(name), target, StringComparison.Ordinal) ||
            !DefineDosDevice(NoBroadcast | RawTarget | Exact | Remove, name, target))

        {
            throw new StudioXException("PIC_DRIVE", $"无法安全撤销 XC8 临时路径 {name}。");
        }
        name = null;
    }

    public void Dispose()
    {
        if (name is null)
        {
            return;
        }
        using var gate = Lock();
        try
        {
            Release();
        }
        finally
        {
            gate.ReleaseMutex();
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetLogicalDrives();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string device, StringBuilder output, uint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DefineDosDevice(uint flags, string name, string target);
}
