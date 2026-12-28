namespace StudioX.Foundation;

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

/// <summary>只在 IDE 拥有的输出树上临时设置完整性标签，保留访问控制表和原始标签。</summary>
[SupportedOSPlatform("windows")]
internal sealed class OutputLabel : IDisposable
{
    private readonly string path;
    private readonly WindowsFileIdentity identity;
    private readonly Mutex lease;
    private readonly nint descriptor;
    private readonly nint original;
    private const uint Label = 0x10;

    internal OutputLabel(string directory, CancellationToken token = default)
    {
        var root = new DirectoryInfo(directory);
        if (!Path.IsPathFullyQualified(directory) || root.Parent is null || !root.Exists ||
            (root.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new StudioXException("TOOL_OUTPUT", "工具输出目录无效：" + directory);
        }
        path = root.FullName;
        identity = WindowsFileIdentity.Read(path) ?? throw new DirectoryNotFoundException(path);
        CheckTree(token);
        using var current = WindowsIdentity.GetCurrent();
        var owner = root.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        if (!current.User!.Equals(owner) && !(owner is SecurityIdentifier group &&
            group.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) && new WindowsPrincipal(current).IsInRole(group)))
        {
            throw new StudioXException("TOOL_OUTPUT", "无法确认输出目录属于当前用户：" + path);
        }
        // 使用内核对象存在期作为排他租约，异步释放不依赖创建线程；短路径和长路径共用文件身份。
        lease = new Mutex(false, @"Global\StudioX.ToolOutput." + identity.Value, out var created);
        try
        {
            if (!created)
            {
                throw new StudioXException("TOOL_OUTPUT_BUSY", "另一工具正在使用输出目录：" + path);
            }
            Check(GetNamedSecurityInfo(WindowsFileIdentity.NativePath(path), 1, Label, 0, 0, 0, out original, out descriptor));
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor("S:(ML;OICI;NW;;;LW)", 1, out var security, out _))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            try
            {
                if (!GetSecurityDescriptorSacl(security, out _, out var acl, out _))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                Apply(acl);
            }
            finally
            {
                LocalFree(security);
            }
        }
        catch
        {
            LocalFree(descriptor);
            lease.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        try
        {
            CheckTree(CancellationToken.None, restoring: true);
            Apply(original);
        }
        finally
        {
            LocalFree(descriptor);
            lease.Dispose();
        }
    }

    private void CheckTree(CancellationToken token, bool restoring = false)
    {
        // 只有撤权时允许重查。整棵树共用退避次数，不能让大量临时索引逐个耗尽等待时间。
        var delayMs = 10;
        var rescans = restoring ? 2 : 0;
        while (!CheckTreeOnce(token, rescans > 0, ref delayMs))
        {
            rescans--;
        }
    }

    private bool CheckTreeOnce(CancellationToken token, bool canRetry, ref int delayMs)
    {
        var root = new DirectoryInfo(path);
        for (var parent = root; parent is not null; parent = parent.Parent)
        {
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new StudioXException("PATH_LINK", "输出目录路径不能包含重解析点：" + parent.FullName);
            }
        }
        if (WindowsFileIdentity.Read(path) != identity)
        {
            throw new StudioXException("TOOL_OUTPUT", "输出目录在执行期间被替换：" + path);
        }
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = true };
        var stable = true;
        foreach (var entry in root.EnumerateFileSystemInfos("*", options))
        {
            token.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new StudioXException("PATH_LINK", "工具输出目录不能含链接：" + entry.FullName);
            }
            if (entry is not FileInfo)
            {
                continue;
            }
            while (true)
            {
                try
                {
                    WindowsFileIdentity.RequireSingleLink(entry.FullName);
                    break;
                }
                catch (Win32Exception error) when (canRetry && error.NativeErrorCode is 2 or 3 or 5 or 32)
                {
                    // clangd 的临时索引已标记删除时，最后一个句柄关闭前仍可枚举，打开却返回 5。
                    // 先在原路径短暂重试；无论文件消失还是恢复可读，必须再通过完整目录校验。
                    if (stable)
                    {
                        System.Diagnostics.Trace.TraceWarning("工具输出清单在收尾时变化，重新核对整个目录。{0}", error);
                        stable = false;
                    }
                    if (error.NativeErrorCode is 2 or 3)
                    {
                        break;
                    }
                    if (delayMs > 320)
                    {
                        throw;
                    }
                    Thread.Sleep(delayMs);
                    delayMs *= 2;
                }
            }
        }
        return stable;
    }

    private void Apply(nint label)
    {
        var result = SetNamedSecurityInfo(WindowsFileIdentity.NativePath(path), 1, Label, 0, 0, 0, label);
        if (result != 5)
        {
            Check(result);
            return;
        }
        // 仅对当前用户自己创建的工具输出目录，申请写入完整性标签所需的 WRITE_OWNER，不改所有者。
        var folder = new DirectoryInfo(path);
        using var user = WindowsIdentity.GetCurrent();
        var rights = folder.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        if (!user.User!.Equals(rights.GetOwner(typeof(SecurityIdentifier))))
        {
            Check(result);
        }
        var saved = rights.GetSecurityDescriptorBinaryForm();
        rights.AddAccessRule(new FileSystemAccessRule(user.User, FileSystemRights.TakeOwnership, InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(rights);
        try
        {
            Check(SetNamedSecurityInfo(WindowsFileIdentity.NativePath(path), 1, Label, 0, 0, 0, label));
        }
        finally
        {
            rights.SetSecurityDescriptorBinaryForm(saved, AccessControlSections.Access);
            folder.SetAccessControl(rights);
        }
    }

    private void Check(uint code)
    {
        if (code != 0)
        {
            throw new Win32Exception((int)code, $"无法设置工具输出目录的完整性标签 {path}，{new Win32Exception((int)code).Message}");
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetNamedSecurityInfo(string name, int type, uint info, nint owner, nint group, nint access, out nint acl, out nint descriptor);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfo(string name, int type, uint info, nint owner, nint group, nint access, nint acl);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorSacl(nint descriptor, out bool present, out nint acl, out bool defaulted);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, int version, out nint descriptor, out uint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    internal static extern nint LocalFree(nint address);
}
