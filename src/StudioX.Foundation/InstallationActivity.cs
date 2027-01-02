namespace StudioX.Foundation;

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

/// <summary>按安装目录协调 IDE、命令行、插件宿主和独立更新器。只保留内核对象句柄，不在安装目录写锁文件。</summary>
public static class InstallationActivity
{
    private const string Installer = "MCUStudioX.Setup";
    private const string InstallLock = "MCUStudioX.Desktop.InstallLock";
    private const string ModernLock = "MCUStudioX.InstallationActivity";
    private const string ProbeVariable = "STUDIOX_UPDATE_PROBE";
    private static readonly HashSet<string> LocalWriters = [];
    // 产品宿主在分发第一条命令前登记。独立更新器只链接本文件，不依赖工具执行代码。
    private static volatile bool applicationHost;
    internal static bool IsApplicationHost => applicationHost;

    public static IDisposable EnterApplication()
    {
        applicationHost = true;
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        // 发布目录下两个宿主各有自己的运行时；开发版则直接使用各自的输出目录。
        if (directory.Parent is { Parent: { } root } runtime &&
            runtime.Name.Equals("runtime", StringComparison.OrdinalIgnoreCase) &&
            (directory.Name.Equals("mcp-host", StringComparison.OrdinalIgnoreCase) ||
             directory.Name.Equals("plugin-host", StringComparison.OrdinalIgnoreCase)))
        {
            directory = root;
        }
        return Enter(directory.FullName, update: false);
    }

    public static IDisposable EnterUpdate(string root) => Enter(root, update: true);

    private static IDisposable Enter(string root, bool update)
    {
        var lease = new Lease();
        try
        {
            var key = Key(root);
            // 双方先发布自身再查对方，同时进入至多双双退让。读者共享同一对象，最后一个进程退出才消失。
            // 不取得 Mutex 的线程所有权，异步续体可在不同线程释放，进程异常退出也不会遗留锁。
            if (!lease.Hold(key + (update ? ".Update" : ".Running")) && update)

            {
                throw new IOException("该目录已有更新器运行，请稍后重试。");
            }

            var first = lease.Hold(InstallLock);
            if (InstallerBusy(update))

            {
                throw new IOException("MCU StudioX 安装器正在运行，请在安装结束后重试。");
            }
            if (update)
            {
                if (Exists(key + ".Running") || HasLegacyProcess(key, !first && !Exists(ModernLock)))

                {
                    throw new IOException("该安装仍在使用，请保存工作并关闭 IDE、命令行和插件宿主后重试。");
                }
                lock (LocalWriters)
                {
                    LocalWriters.Add(key);
                }
                lease.Writer = key;
            }
            else
            {
                var updating = Exists(key + ".Update");
                if (!ConsumeProbe(key, updating))
                {
                    if (updating)

                    {
                        throw new IOException("MCU StudioX 正在更新，请在更新完成后启动。");
                    }
                    CheckPending(root);
                }
            }
            lease.Hold(ModernLock);
            return lease;
        }
        catch (Exception ex)
        {
            lease.Dispose();
            if (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or Win32Exception)

            {
                throw new IOException("无法确认 MCU StudioX 安装目录的使用状态。" + ex.Message, ex);
            }
            throw;
        }
    }

    private static void CheckPending(string root)
    {
        try
        {
            _ = File.GetAttributes(Path.Combine(root, ".studiox-update", "pending.json"));
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        throw new IOException($"上一次更新未完成，请先对安装目录“{root}”运行更新器的 recover 命令。");
    }

    private static bool Exists(string name)
    {
        if (!Mutex.TryOpenExisting(name, out var handle))
        {
            return false;
        }
        handle.Dispose();
        return true;
    }

    private static bool InstallerBusy(bool update)
    {
        if (!Exists(Installer))
        {
            return false;
        }
        // Inno 的 nowait postinstall 可在清理自身、释放 SetupMutex 之前启动桌面。
        // 只给这次交接留出短暂时间；更新器与命令行遇到安装器始终立即退让。
        if (!update && IsDesktop())
        {
            for (var i = 0; i < 30; i++)
            {
                Thread.Sleep(50);
                if (!Exists(Installer))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool IsDesktop() =>
        string.Equals(Path.GetFileName(Environment.ProcessPath), "MCU StudioX.exe", StringComparison.OrdinalIgnoreCase);

    private sealed class Lease : IDisposable
    {
        private readonly List<Mutex> handles = [];
        internal string? Writer
        {
            get; set;
        }

        internal bool Hold(string name)
        {
            handles.Add(new Mutex(false, name, out var created));
            return created;
        }

        public void Dispose()
        {
            if (Writer is { } key)
            {
                lock (LocalWriters)
                {
                    LocalWriters.Remove(key);
                }
                Writer = null;
            }
            for (var index = handles.Count - 1; index >= 0; index--)
            {
                handles[index].Dispose();
            }
        }
    }

    // 旧版 CLI 和 PluginHost 不创建任何锁，升级前还需核对同一安装目录中的实际进程。
    private static bool HasLegacyProcess(string key, bool unknownDesktop)
    {
        foreach (var name in new[] { "MCU StudioX", "StudioX.Cli", "StudioX.PluginHost" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (process.MainModule?.FileName is not { } file)
                        {
                            return true;
                        }
                        var dir = Path.GetDirectoryName(file)!;
                        if (Key(dir) == key || (name != "MCU StudioX" && Key(Path.Combine(dir, "..", "..")) == key))

                        {
                            return true;
                        }
                        // 旧版只有全局安装锁。已定位到其他目录的旧版桌面不应阻止独立副本验证。
                        if (name == "MCU StudioX")
                        {
                            unknownDesktop = false;
                        }
                    }
                    catch (InvalidOperationException) when (process.HasExited)
                    {
                    }
                    catch (Win32Exception) when (process.HasExited)
                    {
                    }
                }
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }
        }
        return unknownDesktop;
    }

    // 单传 --smoke 不能绕过更新状态。临时自动复位事件只允许一次、同目录同输出的桌面启动。
    internal static IDisposable AuthorizeProbe(string root, ProcessStartInfo start, string output)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }
        var key = Key(root);
        lock (LocalWriters)
        {
            if (!LocalWriters.Contains(key))
            {
                throw new IOException("启动验证前未取得该目录的更新锁。");
            }
        }
        var nonce = Guid.NewGuid().ToString("N");
        start.Environment[ProbeVariable] = nonce;
        var gate = new EventWaitHandle(true, EventResetMode.AutoReset, ProbeName(key, output, nonce), out var created);
        if (created)
        {
            return gate;
        }
        gate.Dispose();
        throw new IOException("无法创建独立的更新启动验证会话。");
    }

    private static bool ConsumeProbe(string key, bool updating)
    {
        var nonce = Environment.GetEnvironmentVariable(ProbeVariable);
        if (nonce is null)
        {
            return false;
        }
        Environment.SetEnvironmentVariable(ProbeVariable, null);
        if (!OperatingSystem.IsWindows() || !updating || !IsDesktop() || !Guid.TryParseExact(nonce, "N", out _) ||
            Environment.GetCommandLineArgs() is not [_, "--smoke", var output] ||
            !EventWaitHandle.TryOpenExisting(ProbeName(key, output, nonce), out var gate))
        {
            return false;
        }
        using (gate)
        {
            return gate.WaitOne(0);
        }
    }

    private static string ProbeName(string key, string output, string nonce) =>
        key + ".Probe." + nonce + "." + Hash(Path.GetFullPath(output));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())));

    private static string Key(string root)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (OperatingSystem.IsWindows())
        {
            // 使用目录句柄解析短路径、联接与大小写差异。解析失败不可退回另一把锁。
            using var directory = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (directory.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            var buffer = new StringBuilder(32768);
            var length = GetFinalPathNameByHandle(directory, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            path = buffer.ToString();
        }
        return @"Global\MCUStudioX.Installation." + Hash(path);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW", SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint sharing, IntPtr security, uint creation, uint attributes, IntPtr template);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder buffer, uint capacity, uint flags);
}
