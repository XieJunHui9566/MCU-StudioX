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
    public static Task<ProcessResult> RunAsync(ToolWorkspace workspace, ProcessRequest request, CancellationToken token, bool useShortPaths = false)
        => RunStagedAsync(workspace, request, token, useShortPaths, null);

    // 只供持有版本租约和工具文件只读句柄的宿主使用。工作目录必须仍在本次私有副本中。
    internal static async Task<ProcessResult> RunStagedAsync(ToolWorkspace workspace, ProcessRequest request, CancellationToken token,
        bool useShortPaths, string? verifiedComponent)
    {
        token.ThrowIfCancellationRequested();
        if (request.RequiresDeviceAccess || request.RequiresUserAccess || request.IsPackageDownload || request.WriteDirectories is { Count: > 0 })

        {
            throw new StudioXException("TOOL_MODE", "AppContainer 只能访问本次暂存区，不能申请外部写入或设备权限。");
        }
        var root = workspace.DirectoryPath;
        var executable = ResolveStaged(verifiedComponent ?? root, request.Executable);
        var directory = ResolveStaged(root, request.WorkingDirectory);
        // 容器内部查询短名时不一定能枚举上级目录。在已校验边界内先由父进程解析，不能仅检查空格或非 ASCII 字符。
        if (useShortPaths)
        {
            executable = ShortPath(executable);
            directory = ShortPath(directory);
        }
        SecurityIdentifier[]? capabilities = verifiedComponent is null ? null :
            [ToolCapability.EnsureReadAccess(verifiedComponent, token)];
        using var profile = new Profile(workspace);
        GrantStagedAccess(root, new SecurityIdentifier(profile.Sid), token);
        return await RunCoreAsync(workspace, request, executable, directory, profile.Sid, null, token, capabilities).ConfigureAwait(false);
    }

    internal static void GrantStagedAccess(string root, SecurityIdentifier sid, CancellationToken token)
    {
        // ACL 继承会修改子项。在授权前排除目录链接和与外部共享文件身份的硬链接。
        var folder = new DirectoryInfo(root);
        for (var parent = folder; parent is not null; parent = parent.Parent)

        {
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)

            {
                throw new StudioXException("PATH_LINK", "离线运行目录不能是链接：" + parent.FullName);
            }
        }
        OutputLabel.RequireSingleLinks(root, token);

        // 工具副本和脚本可读、可执行。只有临时数据和运行区可写，禁止在根目录替换工具。
        Grant(folder, FileSystemRights.ReadAndExecute);
        foreach (var name in new[] { "tmp", "local", "roaming", "run" })
        {
            var child = new DirectoryInfo(PathBoundary.Resolve(root, name));
            if (child.Exists)
            {
                Grant(child, FileSystemRights.Modify);
            }
        }

        void Grant(DirectoryInfo directory, FileSystemRights rights)
        {
            token.ThrowIfCancellationRequested();
            var acl = directory.GetAccessControl(AccessControlSections.Access);
            acl.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.ObjectInherit |
                InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(acl);
        }
    }

    internal static async Task<ProcessResult> RunRestrictedAsync(ToolWorkspace workspace, ProcessRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var access = new WindowsToolWriteAccess(workspace, request.WriteDirectories ?? [], request.RequiresDeviceAccess, token,
            request.CompilerScope?.CompilerAccess.Stage);
        if (request.WriteDirectories is { Count: > 0 })

        {
            request.CompilerScope?.GrantCliTemporaryDirectory(workspace.TemporaryDirectory, token);
        }
        var cwd = string.IsNullOrEmpty(request.WorkingDirectory) ? workspace.DirectoryPath : Path.GetFullPath(request.WorkingDirectory);
        return await RunCoreAsync(workspace, request, request.Executable, cwd, 0, access, token).ConfigureAwait(false);
    }

    internal static async Task<ProcessResult> RunCoreAsync(ToolWorkspace workspace, ProcessRequest request, string executable, string directory,
        nint sid, WindowsToolWriteAccess? restricted, CancellationToken token, IReadOnlyList<SecurityIdentifier>? toolAccess = null)
    {
        using var timeout = new CancellationTokenSource(request.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
        token.ThrowIfCancellationRequested();
        using var process = ToolProtocolProcess.Start(workspace, request, executable, directory, sid, restricted, toolAccess);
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

    internal static Process Launch(nint sid, WindowsToolWriteAccess? restricted, string executable, IReadOnlyList<string> arguments, string directory,
        Dictionary<string, string> environment, SafeFileHandle job, SafePipeHandle input, SafePipeHandle output, SafePipeHandle error,
        IReadOnlyList<SecurityIdentifier>? toolAccess)
    {
        // 只给本次私有副本添加权限，保持工程和已安装工具的 ACL 不变。
        try
        {
            // 离线工具不加载 AppInit、全局窗口钩子等旧式扩展。硬件进程保留原有驱动和厂商运行环境。
            var mitigate = restricted is null || !restricted.DeviceAccess;
            using var attributes = new Attributes((restricted is null ? 3 : 2) + (mitigate ? 1 : 0));
            if (mitigate)
            {
                // PROC_THREAD_ATTRIBUTE_MITIGATION_POLICY，EXTENSION_POINT_DISABLE_ALWAYS_ON (1ULL << 32)。
                attributes.Add(0x00020007, IntPtr.Size == 8 ? [unchecked((nint)(1L << 32))] : [0, 1]);
            }
            if (restricted is null)
            {
                attributes.AddSecurityCapabilities(sid, toolAccess ?? []);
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

    internal sealed class Profile : IDisposable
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
            // Windows 会把容器内的 TEMP/TMP 重定向到私有 LOCALAPPDATA 下的包路径。
            // 在授权运行区前创建，编译器及其子进程才能创建临时目标文件。
            Directory.CreateDirectory(PathBoundary.Resolve(workspace.DirectoryPath,
                "local/Packages/" + name.ToLowerInvariant() + "/AC/Temp"));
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

        internal void AddSecurityCapabilities(nint containerSid, IReadOnlyList<SecurityIdentifier> capabilities)
        {
            nint entries = 0;
            if (capabilities.Count != 0)
            {
                // SID_AND_ATTRIBUTES 在 x86/x64 均占两个指针宽度，SE_GROUP_ENABLED = 4。
                var records = new nint[checked(capabilities.Count * 2)];
                for (var i = 0; i < capabilities.Count; i++)
                {
                    var sid = capabilities[i];
                    if (!sid.Value.StartsWith("S-1-15-3-1024-", StringComparison.Ordinal))

                    {
                        throw new InvalidOperationException("仅接受私有工具能力 SID。");
                    }
                    var data = new byte[sid.BinaryLength];
                    sid.GetBinaryForm(data, 0);
                    var pointer = Marshal.AllocHGlobal(data.Length);
                    values.Add(pointer);
                    Marshal.Copy(data, 0, pointer, data.Length);
                    records[i * 2] = pointer;
                    records[i * 2 + 1] = 4;
                }
                entries = Marshal.AllocHGlobal(checked(records.Length * IntPtr.Size));
                values.Add(entries);
                Marshal.Copy(records, 0, entries, records.Length);
            }
            Add(0x00020009, IntPtr.Size == 8 ? [containerSid, entries, capabilities.Count] :
                [containerSid, entries, capabilities.Count, 0]);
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
