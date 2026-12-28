namespace StudioX.Foundation;

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

/// <summary>可完整暂存的离线任务。Windows 在第一条指令执行前设置无网络能力的 AppContainer 和进程组。</summary>
[SupportedOSPlatform("windows")]
public static class WindowsOfflineTool
{
    public static async Task<ProcessResult> RunAsync(ToolWorkspace workspace, ProcessRequest request, CancellationToken token, bool useShortPaths = false)
    {
        token.ThrowIfCancellationRequested();
        var root = workspace.DirectoryPath;
        var executable = ResolveStaged(root, request.Executable);
        var directory = ResolveStaged(root, request.WorkingDirectory);
        // 容器内部查询短名时不一定能枚举上级目录。在已校验边界内先由父进程解析，不能仅检查空格或非 ASCII 字符。
        if (useShortPaths)
        {
            executable = ShortPath(executable);
            directory = ShortPath(directory);
        }
        using var profile = new Profile(workspace);
        return await RunCoreAsync(workspace, request, executable, directory, profile.Sid, null, token).ConfigureAwait(false);
    }

    internal static async Task<ProcessResult> RunRestrictedAsync(ToolWorkspace workspace, ProcessRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var access = new WindowsToolWriteAccess(workspace, request.WriteDirectories ?? [], request.RequiresDeviceAccess, token);
        var cwd = string.IsNullOrEmpty(request.WorkingDirectory) ? workspace.DirectoryPath : Path.GetFullPath(request.WorkingDirectory);
        return await RunCoreAsync(workspace, request, request.Executable, cwd, 0, access, token).ConfigureAwait(false);
    }

    private static async Task<ProcessResult> RunCoreAsync(ToolWorkspace workspace, ProcessRequest request, string executable, string directory,
        nint sid, WindowsToolWriteAccess? restricted, CancellationToken token)
    {
        using var timeout = new CancellationTokenSource(request.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
        using var process = ToolProtocolProcess.Start(workspace, request, executable, directory, sid, restricted);
        return await ProcessRunner.MonitorAsync(process.Child, process.Job, process.StandardOutput, process.StandardError,
            process.StandardInput, request, linked, token).ConfigureAwait(false);
    }

    private static string ShortPath(string path)
    {
        var buffer = new StringBuilder(32768);
        var length = GetShortPathName(path, buffer, buffer.Capacity);
        if (length == 0 || length >= buffer.Capacity)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        return buffer.ToString();
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetShortPathName(string path, StringBuilder result, int size);

    private static string ResolveStaged(string root, string path)
    {
        if (HostPlatform.PathComparer.Equals(Path.GetFullPath(path), root))
        {
            return root;
        }
        return PathBoundary.Resolve(root, Path.GetRelativePath(root, path).Replace('\\', '/'));
    }

    internal static Process Launch(nint sid, WindowsToolWriteAccess? restricted, string root, string executable, IReadOnlyList<string> arguments, string directory,
        Dictionary<string, string> environment, SafeFileHandle job, SafePipeHandle input, SafePipeHandle output, SafePipeHandle error)
    {
        // 只给本次私有副本添加权限，保持工程和已安装工具的 ACL 不变。
        try
        {
            using var attributes = new Attributes(restricted is null ? 3 : 2);
            if (restricted is null)
            {
                var folder = new DirectoryInfo(root);
                if ((folder.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new StudioXException("PATH_LINK", "离线运行目录不能是链接。");
                }
                var acl = folder.GetAccessControl(AccessControlSections.Access);
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.Modify,
                    InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
                folder.SetAccessControl(acl);
                attributes.Add(0x00020009, IntPtr.Size == 8 ? [sid, 0, 0] : [sid, 0, 0, 0]); // SECURITY_CAPABILITIES，零 capability
            }
            attributes.Add(0x0002000D, job.DangerousGetHandle()); // JOB_LIST
            var info = new StartupInfo
            {
                Desktop = restricted?.Desktop.Name ?? 0,
                Size = Marshal.SizeOf<StartupInfo>(),
                Flags = 0x100,
                Attributes = attributes.Pointer,
                Input = input.DangerousGetHandle(),
                Output = output.DangerousGetHandle(),
                Error = error.DangerousGetHandle()
            };
            attributes.Add(0x00020002, info.Input, info.Output, info.Error); // HANDLE_LIST
            var command = new StringBuilder(Quote(executable));
            foreach (var argument in arguments)
            {
                command.Append(' ').Append(Quote(argument));
            }
            var block = string.Join('\0', environment.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => kv.Key + "=" + kv.Value)) + "\0\0";
            const uint flags = 0x08000000 | 0x00080000 | 0x400 | 0x4;
            ProcessInfo pi;
            var ok = restricted is null
                ? CreateProcess(executable, command, 0, 0, true, flags, block, directory, ref info, out pi)
                : CreateProcessAsUser(restricted.Token, executable, command, 0, 0, true, flags, block, directory, ref info, out pi);
            if (!ok)
            {
                var code = Marshal.GetLastWin32Error();
                throw new Win32Exception(code, $"无法启动隔离工具 {executable}，{new Win32Exception(code).Message}");
            }
            using var nativeProcess = new SafeFileHandle(pi.Process, true);
            using var thread = new SafeFileHandle(pi.Thread, true);
            var process = Process.GetProcessById(pi.ProcessId);
            try
            {
                _ = process.SafeHandle;
                if (ResumeThread(thread) == uint.MaxValue)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                return process;
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        finally
        {
            GC.KeepAlive(job);
            GC.KeepAlive(input);
            GC.KeepAlive(output);
            GC.KeepAlive(error);
        }
    }

    private const string ProfilePrefix = "StudioX.Offline.";

    internal static void RemoveProfile(string id)
    {
        var result = DeleteAppContainerProfile(ProfilePrefix + id);
        if (result < 0 && (uint)result is not (0x80070002 or 0x80070003))
        {
            throw new IOException($"无法删除工具 AppContainer 配置 {id}，HRESULT=0x{result:X8}。", Marshal.GetExceptionForHR(result));
        }
    }

    private sealed class Profile : IDisposable
    {
        private readonly ToolWorkspace workspace;
        private readonly string id;
        internal nint Sid
        {
            get;
        }

        internal Profile(ToolWorkspace workspace)
        {
            this.workspace = workspace;
            id = Path.GetFileName(workspace.DirectoryPath);
            var name = ProfilePrefix + id;
            workspace.SetProfilePending(true);
            var result = CreateAppContainerProfile(name, name, name, 0, 0, out var sid);
            if (result < 0)
            {
                workspace.SetProfilePending(false);
                Marshal.ThrowExceptionForHR(result);
            }
            Sid = sid;
        }

        public void Dispose()
        {
            FreeSid(Sid);
            try
            {
                RemoveProfile(id);
                workspace.SetProfilePending(false);
            }
            catch (IOException error)
            {
                // 不覆盖工具原始诊断。工作区关闭时重试，仍失败则保留租约供下次启动回收。
                Trace.TraceWarning("保留待回收工具配置 {0}，{1}", id, error.Message);
            }
        }
    }

    private static string Quote(string text)
    {
        if (text.Contains('\0'))
        {
            throw new ArgumentException("命令参数含有空字符。");
        }
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in text)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }
            result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    private sealed class Attributes : IDisposable
    {
        private readonly List<nint> values = [];
        internal nint Pointer
        {
            get;
        }

        internal Attributes(int count)
        {
            nuint size = 0;
            InitializeProcThreadAttributeList(0, count, 0, ref size);
            Pointer = Marshal.AllocHGlobal(checked((nint)size));
            if (!InitializeProcThreadAttributeList(Pointer, count, 0, ref size))
            {
                var code = Marshal.GetLastWin32Error();
                Marshal.FreeHGlobal(Pointer);
                throw new Win32Exception(code);
            }
        }

        internal void Add(nuint key, params nint[] data)
        {
            var bytes = data.Length * IntPtr.Size;
            var address = Marshal.AllocHGlobal(bytes);
            values.Add(address);
            Marshal.Copy(data, 0, address, data.Length);
            if (!UpdateProcThreadAttribute(Pointer, 0, key, address, (nuint)bytes, 0, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        public void Dispose()
        {
            DeleteProcThreadAttributeList(Pointer);
            Marshal.FreeHGlobal(Pointer);
            foreach (var address in values)
            {
                Marshal.FreeHGlobal(address);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedPointer, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CreateAppContainerProfile(string name, string display, string description, nint capabilities, int count, out nint sid);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeleteAppContainerProfile(string name);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll")]
    private static extern nint FreeSid(nint sid);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint attributes, int count, int flags, ref nuint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint key, nint value, nuint size, nint previous, nint returned);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, StringBuilder command, nint processAttributes, nint threadAttributes,
        bool inherit, uint flags, string environment, string directory, ref StartupInfo startup, out ProcessInfo process);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string application, StringBuilder command,
        nint processAttributes, nint threadAttributes, bool inherit, uint flags, string environment, string directory,
        ref StartupInfo startup, out ProcessInfo process);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);
}
