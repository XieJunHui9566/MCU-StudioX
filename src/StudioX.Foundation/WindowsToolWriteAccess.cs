namespace StudioX.Foundation;

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

/// <summary>需要原始绝对路径和子进程管道的 Windows 构建。降低整个进程树的完整性，不向工具授予宿主写权限。</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsToolWriteAccess : IDisposable
{
    private readonly List<OutputLabel> outputs = [];
    internal ToolDesktop Desktop
    {
        get;
    }
    internal SafeAccessTokenHandle Token
    {
        get;
    }
    internal bool DeviceAccess
    {
        get;
    }

    internal WindowsToolWriteAccess(ToolWorkspace work, IReadOnlyList<string> directories, bool deviceAccess = false,
        CancellationToken cancellationToken = default, string? compilerSid = null)
    {
        DeviceAccess = deviceAccess;
        cancellationToken.ThrowIfCancellationRequested();
        using var user = WindowsIdentity.GetCurrent(TokenAccessLevels.Duplicate | TokenAccessLevels.Query |
            TokenAccessLevels.AssignPrimary | TokenAccessLevels.AdjustDefault);
        if (!CreateRestrictedToken(user.AccessToken, 1, 0, 0, 0, 0, 0, 0, out var token))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        Token = token;
        try
        {
            Desktop = new ToolDesktop(user.User!, deviceAccess, compilerSid);
            if (deviceAccess)
            {
                if (directories.Count > 0)
                {
                    throw new StudioXException("TOOL_MODE", "硬件访问不能混用构建目录策略。");
                }
                return;
            }
            var low = new SecurityIdentifier("S-1-16-4096");
            var bytes = new byte[low.BinaryLength];
            low.GetBinaryForm(bytes, 0);
            var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                var label = new MandatoryLabel { Sid = pinned.AddrOfPinnedObject(), Attributes = 0x20 };
                if (!SetTokenInformation(token, 25, ref label, Marshal.SizeOf<MandatoryLabel>() + bytes.Length))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
            }
            finally
            {
                pinned.Free();
            }
            outputs.Add(new OutputLabel(work.DirectoryPath, cancellationToken));
            foreach (var output in directories.Distinct(HostPlatform.PathComparer))
            {
                outputs.Add(new OutputLabel(output, cancellationToken));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Token.Dispose();
        List<Exception>? errors = null;
        Release(Desktop);
        foreach (var output in outputs.AsEnumerable().Reverse())
        {
            Release(output);
        }
        outputs.Clear();
        if (errors is not null)
        {
            throw new AggregateException("工具权限还原失败。", errors);
        }

        void Release(IDisposable? resource)
        {
            try
            {
                resource?.Dispose();
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MandatoryLabel
    {
        public nint Sid;
        public uint Attributes;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int type, ref MandatoryLabel info, int size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle token, uint flags, int disableCount, nint disable,
        int deleteCount, nint delete, int restrictCount, nint restrict, out SafeAccessTokenHandle restricted);
}
