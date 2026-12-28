namespace StudioX.Engine;

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using StudioX.Foundation;

/// <summary>仅在新建的私有目录上启用压缩继承，原文件格式、独立副本和沙箱权限保持不变。</summary>
internal static class PrivateDirectoryCompression
{
    internal static void Enable(string root, string relative)
    {
        // FAT、部分网络卷及不支持压缩的簇大小可直接使用普通目录，不降低校验或改变沙箱。
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        const uint genericReadWrite = 0xc0000000;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;
        const uint openReparsePoint = 0x00200000;
        const uint setCompression = 0x0009c040;
        using var handle = CreateFile(PathBoundary.Resolve(root, relative), genericReadWrite, FileShare.ReadWrite,
            IntPtr.Zero, openExisting, backupSemantics | openReparsePoint, IntPtr.Zero);
        ushort formatDefault = 1;
        if (handle.IsInvalid || !DeviceIoControl(handle, setCompression, ref formatDefault, sizeof(ushort),
                IntPtr.Zero, 0, out _, IntPtr.Zero))

        {
            Trace.TraceInformation("新目录使用普通存储，未启用卷压缩。系统状态 {0}", Marshal.GetLastWin32Error());
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint control, ref ushort input, int size,
        IntPtr output, int outputSize, out uint returned, IntPtr overlapped);
}
