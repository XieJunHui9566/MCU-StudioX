namespace StudioX.Foundation;

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

/// <summary>短暂只读获取文件身份与创建时间；不持有会阻止 Windows 原子替换或目录移动的句柄。</summary>
public sealed record WindowsFileIdentity(string Value)
{
    public static WindowsFileIdentity? Read(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        // FILE_READ_ATTRIBUTES、共享读写删除、OPEN_EXISTING、BACKUP_SEMANTICS + OPEN_REPARSE_POINT。
        using var handle = CreateFile(NativePath(path), 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is 2 or 3)
            {
                return null;
            }
            throw new Win32Exception(error, "读取文件身份失败：" + path);
        }
        if (!GetFileInformationByHandleEx(handle, 18, out var info, (uint)Marshal.SizeOf<FileIdInfo>()))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new Win32Exception(error, "读取 FILE_ID_INFO 失败：" + path);
        }
        if (!GetBasicInformation(handle, 0, out var basic, (uint)Marshal.SizeOf<FileBasicInfo>()))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "读取 FILE_BASIC_INFO 失败：" + path);
        }
        return new($"{info.Volume:x16}:{info.Low:x16}{info.High:x16}:{basic.Creation:x16}");
    }

    // P/Invoke 不会像 System.IO 那样自动扩展长路径，SDK 的文件名可能超过 MAX_PATH。
    internal static string NativePath(string path)
    {
        if (path.Length < 248 || path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    // 一个文件的完整性标签由所有硬链接共享。输出树不能借此改变外部同一文件的权限。
    internal static void RequireSingleLink(string path)
    {
        using var handle = CreateFile(NativePath(path), 0x80, 7, 0, 3, 0x02200000, 0);
        RequireSingleLink(handle, path);
    }

    /// <summary>取回隔离工具产物时，使用同一个只读句柄检查并读取文件，避免二次按路径打开。</summary>
    public static void RequireSingleLink(SafeFileHandle handle, string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }
        // 通过同一个内核句柄一次获取文件类型和链接数，避免按路径再次解析。
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))

        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "无法确认输出文件的链接数：" + path);
        }
        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
        {
            throw new StudioXException("PATH_LINK", "工具产物必须是普通文件：" + path);
        }
        if (info.NumberOfLinks != 1)
        {
            throw new StudioXException("PATH_LINK", "工具输出目录不能含多重硬链接：" + path);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, LastAccess, LastWrite;
        public uint Volume, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume, Low, High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long Creation, Access, Write, Change;
        public uint Attributes;
    }

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FileIdInfo info, uint size);

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasicInformation(SafeFileHandle handle, int informationClass, out FileBasicInfo info, uint size);
}
