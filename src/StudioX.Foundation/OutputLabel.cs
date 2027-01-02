namespace StudioX.Foundation;

using System.ComponentModel;
using System.IO.Enumeration;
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
        token.ThrowIfCancellationRequested();
        // 使用内核对象存在期作为排他租约，异步释放不依赖创建线程；短路径和长路径共用文件身份。
        lease = new Mutex(false, @"Global\StudioX.ToolOutput." + identity.Value, out var created);
        try
        {
            if (!created)
            {
                throw new StudioXException("TOOL_OUTPUT_BUSY", "另一工具正在使用输出目录：" + path);
            }
            // 取得租约后再扫描，避免并发构建时遍历另一工具正在改动的整棵输出树。
            CheckTree(token);
            using var current = WindowsIdentity.GetCurrent();
            var owner = root.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            if (!current.User!.Equals(owner) && !(owner is SecurityIdentifier group &&
                group.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) && new WindowsPrincipal(current).IsInRole(group)))
            {
                throw new StudioXException("TOOL_OUTPUT", "无法确认输出目录属于当前用户：" + path);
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
                token.ThrowIfCancellationRequested();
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
        if (!restoring)
        {
            RequireOriginalDirectory();
            RequireSingleLinks(path, token);
            return;
        }
        // 只有撤权时允许重查。整棵树共用退避次数，不能让大量临时索引逐个耗尽等待时间。
        var delayMs = 10;
        var rescans = 2;
        while (!CheckTreeOnce(token, rescans > 0, ref delayMs))
        {
            rescans--;
        }
    }

    private void RequireOriginalDirectory()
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
    }

    // 大型 SDK 和构建输出逐文件查链接数。仅并行只读查询，不缓存安全判断，全部通过后才可修改 ACL。
    internal static void RequireSingleLinks(string path, CancellationToken token)
    {
        var workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        foreach (var batch in EnumerateRegularFiles(path, token).Chunk(1024))
        {
            if (batch.Length < 128 || workers == 1)
            {
                foreach (var file in batch)
                {
                    token.ThrowIfCancellationRequested();
                    WindowsFileIdentity.RequireSingleLink(file);
                }
                continue;
            }
            try
            {
                Parallel.ForEach(batch, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token },
                    WindowsFileIdentity.RequireSingleLink);
            }
            catch (AggregateException error)
            {
                // 保持原有 PATH_LINK 或 Win32 诊断，不能因线程调度改变调用方的错误分类。
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.Flatten().InnerExceptions[0]).Throw();
            }
        }
    }

    private static IEnumerable<string> EnumerateRegularFiles(string path, CancellationToken token)
    {
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = true };
        // 直接读取目录记录的属性，仅为实际需要打开的文件分配路径，绝不跟随目录链接。
        return new FileSystemEnumerable<string>(path, static (ref FileSystemEntry entry) => entry.ToFullPath(), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
            {
                token.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)

                {
                    throw new StudioXException("PATH_LINK", "工具输出目录不能含链接：" + entry.ToFullPath());
                }
                return !entry.IsDirectory;
            },
            ShouldRecursePredicate = static (ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0
        };
    }

    private bool CheckTreeOnce(CancellationToken token, bool canRetry, ref int delayMs)
    {
        RequireOriginalDirectory();
        var stable = true;
        foreach (var file in EnumerateRegularFiles(path, token))
        {
            while (true)
            {
                try
                {
                    WindowsFileIdentity.RequireSingleLink(file);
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
        // 大目录扫描可能耗时较长，设置和还原标签前再次确认父链及根身份。
        RequireOriginalDirectory();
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
