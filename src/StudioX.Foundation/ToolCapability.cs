namespace StudioX.Foundation;

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

/// <summary>只为调用方已校验且持有使用租约的组件版本分配私有读取能力。</summary>
[SupportedOSPlatform("windows")]
internal static class ToolCapability
{
    internal static SecurityIdentifier EnsureReadAccess(string toolsetRoot, CancellationToken token, bool restrictedToken = false,
        string? arduinoFingerprint = null)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(toolsetRoot) || Path.GetFullPath(toolsetRoot).StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(toolsetRoot)!).DriveType == DriveType.Network)

        {
            throw new StudioXException("TOOL_CAPABILITY", "构建工具组件必须使用本机完整路径：" + toolsetRoot);
        }
        var root = new DirectoryInfo(toolsetRoot);
        try
        {
            RequireComponent(root, arduinoFingerprint);
            var identity = WindowsFileIdentity.Read(root.FullName) ?? throw new DirectoryNotFoundException(root.FullName);
            // 8.3 路径、大小写差异和原路径使用同一授权。同一路径更新组件时不随清单变化累积规则。
            var canonical = new StringBuilder(32768);
            var length = GetLongPathName(WindowsFileIdentity.NativePath(root.FullName), canonical, (uint)canonical.Capacity);
            if (length == 0 || length >= canonical.Capacity)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            using var current = WindowsIdentity.GetCurrent();
            var user = current.User ?? throw new StudioXException("TOOL_CAPABILITY", "无法确定当前用户的安全标识。");
            var path = Path.TrimEndingDirectorySeparator(canonical.ToString());
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                path = path[4..];
            }
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user.Value + "|" + path.ToUpperInvariant())));
            // CreateRestrictedToken 不接受 AppContainer 能力 SID。独立生成只参与二次权限检查的标识，
            // 不创建本机帐户，不把标识加入用户组，也不与 AppContainer 的可读范围混用。
            var sid = restrictedToken
                ? RestrictionId(SHA256.HashData(Encoding.UTF8.GetBytes("StudioX.RestrictedToolset." + key)))
                : Derive("StudioX.ReadToolset." + key);
            var rule = new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute,
                InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit, PropagationFlags.None,
                AccessControlType.Allow);

            // 锁按文件身份而非用户区分，多实例同时为同一目录写不同用户的 ACE 时也必须串行。
            using var gate = new Mutex(false, @"Global\StudioX.ToolCapability." + identity.Value);
            try
            {
                while (!gate.WaitOne(100))
                {
                    token.ThrowIfCancellationRequested();
                }
            }
            catch (AbandonedMutexException)
            { /* 已取得互斥量，重新读取实际目录权限。 */
            }
            try
            {
                token.ThrowIfCancellationRequested();
                RequireComponent(root, arduinoFingerprint, identity);
                if (HasRule(root.GetAccessControl(AccessControlSections.Access), rule))
                {
                    return sid;
                }
                // ToolsetCatalog 已核实内容清单。首次向新目录写权限前再核对位置，不依赖工具库根目录名称。
                if (arduinoFingerprint is null)
                {
                    using var manifest = File.OpenRead(PathBoundary.Resolve(root.FullName, "toolset.json"));
                    var component = JsonSerializer.Deserialize<ManifestIdentity>(manifest, JsonStore.Options);
                    if (component is not { FormatVersion: 1 } ||
                        !root.Name.Equals(component.Version, StringComparison.OrdinalIgnoreCase) ||
                        !root.Parent!.Name.Equals(component.Id, StringComparison.OrdinalIgnoreCase))

                    {
                        throw new StudioXException("TOOL_CAPABILITY", "组件清单与工具目录不匹配：" + root.FullName);
                    }
                }
                // 设置可继承的规则会传播到现有子项。只在首次安装规则前检查整个版本目录。
                OutputLabel.RequireSingleLinks(root.FullName, token);
                token.ThrowIfCancellationRequested();
                RequireComponent(root, arduinoFingerprint, identity);
                var access = root.GetAccessControl(AccessControlSections.Access);
                if (!HasRule(access, rule))
                {
                    access.AddAccessRule(rule);
                    root.SetAccessControl(access);
                    RequireComponent(root, arduinoFingerprint, identity);
                    if (!HasRule(root.GetAccessControl(AccessControlSections.Access), rule))

                    {
                        throw new StudioXException("TOOL_CAPABILITY", "未能确认组件的私有读取权限：" + root.FullName);
                    }
                }
                return sid;
            }
            finally
            {
                gate.ReleaseMutex();
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or Win32Exception or JsonException)
        {
            throw new StudioXException("TOOL_CAPABILITY", $"无法为构建沙箱设置组件的只读权限：{root.FullName}。{error.Message}", error);
        }
    }

    private sealed record ManifestIdentity(int FormatVersion, string Id, string Version);

    internal static SecurityIdentifier RestrictionId(byte[] hash) => new(FormattableString.Invariant(
        $"S-1-5-21-{BitConverter.ToUInt32(hash, 0)}-{BitConverter.ToUInt32(hash, 4)}-{BitConverter.ToUInt32(hash, 8)}-{BitConverter.ToUInt32(hash, 12)}"));

    internal static SecurityIdentifier CommandAccess() => Derive("StudioX.Custom." + Guid.NewGuid().ToString("N"));

    private static void RequireComponent(DirectoryInfo root, string? arduinoFingerprint, WindowsFileIdentity? expected = null)
    {
        for (DirectoryInfo? part = root; part is not null; part = part.Parent)
        {
            part.Refresh();
            if (!part.Exists || (part.Attributes & FileAttributes.ReparsePoint) != 0)

            {
                throw new StudioXException("PATH_LINK", "工具组件目录缺失或包含链接：" + part.FullName);
            }
        }
        // ArduinoRuntime 已逐文件核对 seed/packages 并持有独占租约。只给该指纹的副本授权，
        // 不向编译器开放相邻的 CLI 配置、用户标识、索引或下载缓存。
        var correctRoot = arduinoFingerprint is null ? File.Exists(PathBoundary.Resolve(root.FullName, "toolset.json")) :
            arduinoFingerprint.Length == 64 && arduinoFingerprint.All(char.IsAsciiHexDigit) &&
            root.Name == "packages" && root.Parent?.Name == "data" &&
            root.Parent.Parent?.Name == arduinoFingerprint[..20] && root.Parent.Parent.Parent?.Name == "r" &&
            root.Parent.Parent.Parent.Parent?.Name == "arduino";
        if (root.Parent?.Parent is null || !correctRoot ||
            File.Exists(Path.Combine(root.FullName, "release.json")) ||
            File.Exists(Path.Combine(root.FullName, ".studiox", "project.json")) ||
            expected is not null && WindowsFileIdentity.Read(root.FullName) != expected)

        {
            throw new StudioXException("TOOL_CAPABILITY", "只能授权已校验的工具组件版本目录：" + root.FullName);
        }
    }

    private static bool HasRule(DirectorySecurity access, FileSystemAccessRule expected)
    {
        var found = false;
        foreach (FileSystemAccessRule rule in access.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (!rule.IdentityReference.Equals(expected.IdentityReference))
            {
                continue;
            }
            if (rule.IsInherited || rule.AccessControlType != AccessControlType.Allow ||
                rule.FileSystemRights != expected.FileSystemRights || rule.InheritanceFlags != expected.InheritanceFlags ||
                rule.PropagationFlags != PropagationFlags.None)

            {
                throw new StudioXException("TOOL_CAPABILITY", "已有工具能力权限与只读策略不一致。");
            }
            found = true;
        }
        return found;
    }

    private static SecurityIdentifier Derive(string name)
    {
        if (!DeriveCapabilitySidsFromName(name, out var groups, out var groupCount, out var sids, out var count))

        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        try
        {
            if (count != 1 || sids == 0)
            {
                throw new StudioXException("TOOL_CAPABILITY", "未能解析唯一的工具能力。");
            }
            var sid = new SecurityIdentifier(Marshal.ReadIntPtr(sids));
            if (!sid.Value.StartsWith("S-1-15-3-1024-", StringComparison.Ordinal))

            {
                throw new StudioXException("TOOL_CAPABILITY", "只能为组件分配独立的命名能力。");
            }
            return sid;
        }
        finally
        {
            Release(groups, groupCount);
            Release(sids, count);
        }
    }

    private static void Release(nint array, uint size)
    {
        if (array == 0)
        {
            return;
        }
        for (var i = 0; i < size; ++i)
        {
            LocalFree(Marshal.ReadIntPtr(array, i * IntPtr.Size));
        }
        LocalFree(array);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernelbase.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool DeriveCapabilitySidsFromName(string name, out nint groups, out uint groupCount,
        out nint sids, out uint count);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint block);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetLongPathName(string path, StringBuilder result, uint size);
}
