namespace StudioX.Foundation;

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

/// <summary>仅供工具启动的不可见桌面。保留交互桌面和窗口站原有的权限。</summary>
[SupportedOSPlatform("windows")]
internal sealed class ToolDesktop : IDisposable
{
    private readonly nint handle;
    internal nint Name
    {
        get;
    }

    internal ToolDesktop(SecurityIdentifier user, bool deviceAccess, string? compilerSid = null)
    {
        var name = "StudioX_" + Guid.NewGuid().ToString("N");
        // 需要 USER32 的子工具只访问本次新建的不可见桌面，硬件会话不共享此标识。
        var compiler = !deviceAccess && compilerSid is not null ? $"(A;;GA;;;{new SecurityIdentifier(compilerSid).Value})" : "";
        var descriptorText = $"D:P(A;;GA;;;{user.Value})" + compiler + (deviceAccess ? "" : "S:(ML;;NW;;;LW)");
        if (!OutputLabel.ConvertStringSecurityDescriptorToSecurityDescriptor(descriptorText, 1, out var descriptor, out _))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), SecurityDescriptor = descriptor };
            handle = CreateDesktop(name, 0, 0, 0, 0x01ff, ref attributes);
            if (handle == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            Name = Marshal.StringToHGlobalUni(name);
        }
        finally
        {
            OutputLabel.LocalFree(descriptor);
        }
    }

    public void Dispose()
    {
        Marshal.FreeHGlobal(Name);
        if (!CloseDesktop(handle))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public nint SecurityDescriptor;
        public int Inherit;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, ref SecurityAttributes attributes);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(nint desktop);
}
