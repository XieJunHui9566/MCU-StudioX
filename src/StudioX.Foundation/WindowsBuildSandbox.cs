namespace StudioX.Foundation;

using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

/// <summary>正式构建保留源码、编译器和调试符号路径。配置、构建共享一个未授予网络能力的临时身份。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsBuildSandbox : IDisposable
{
    private readonly ToolWorkspace workspace = new();
    private readonly ToolWorkspace? compilerWorkspace;
    private readonly WindowsOfflineTool.Profile? profile;
    private readonly OutputLabel? scratch;
    private readonly SecurityIdentifier sid;
    private readonly SecurityIdentifier[] capabilities;
    private readonly SecurityIdentifier? commandSid;
    private readonly SecurityIdentifier[]? commandCapabilities;
    private readonly Stack<(FileSystemInfo Entry, WindowsFileIdentity Identity, bool Tree)> grants = new();
    private readonly Mutex? lease;
    private readonly string program;
    private readonly string output;
    private readonly string? generatedRoot;
    private readonly bool arduino;
    private readonly bool readOnly;
    private bool disposed;

    // Arduino CLI 的输入、工具缓存和输出不在同一个目录下。输出标签及其排他租约仍由
    // WindowsToolWriteAccess 随 CLI 作业持有，编译阶段不获得相邻下载、索引和上传目录的访问权。
    internal WindowsBuildSandbox(string launcher, string packages, string fingerprint, string sketch,
        string libraries, string build, string buildCache, CancellationToken token)
    {
        try
        {
            program = Path.GetFullPath(launcher);
            arduino = true;
            output = Path.GetFullPath(build);
            foreach (var path in new[] { build, sketch, libraries, buildCache })

            {
                if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
                                    new DirectoryInfo(path).Parent is null || new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)

                {
                    throw new StudioXException("BUILD_SCOPE", "Arduino 编译目录必须位于本机磁盘。");
                }
            }
            capabilities = [ToolCapability.EnsureReadAccess(packages, token, true, fingerprint)];
            sid = ToolCapability.RestrictionId(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            scratch = new OutputLabel(CompilerTemp, token);
            Grant(new DirectoryInfo(CompilerTemp), true, true, token);
            Grant(new FileInfo(program), false, false, token);
            GrantProjectInputs(new DirectoryInfo(sketch), token);
            GrantProjectInputs(new DirectoryInfo(libraries), token);
            Grant(new DirectoryInfo(buildCache), true, false, token);
            Grant(new DirectoryInfo(output), true, true, token);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // 组件附带的分析器和依赖查询无需接触源码树。目录只允许访问目录对象，不继承到文件。
    internal WindowsBuildSandbox(string executable, string componentDirectory, IReadOnlyList<string> inputs, CancellationToken token,
        string? readOnlyProject = null)
    {
        try
        {
            readOnly = true;
            token.ThrowIfCancellationRequested();
            program = Path.GetFullPath(executable);
            var component = Path.TrimEndingDirectorySeparator(Path.GetFullPath(componentDirectory));
            if (!Path.IsPathFullyQualified(executable) || !Path.IsPathFullyQualified(componentDirectory) ||
                !program.StartsWith(component + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))

            {
                throw new StudioXException("TOOL_SCOPE", "只读分析程序必须来自本次锁定的组件。");
            }
            CheckParents(new FileInfo(program).Directory);
            WindowsFileIdentity.RequireSingleLink(program);
            capabilities = [ToolCapability.EnsureReadAccess(component, token)];
            profile = new WindowsOfflineTool.Profile(workspace);
            sid = new SecurityIdentifier(profile.Sid);
            output = Directory.CreateDirectory(Path.Combine(workspace.DirectoryPath, "run")).FullName;
            WindowsOfflineTool.GrantStagedAccess(workspace.DirectoryPath, sid, token);
            GrantInputs(inputs, token);
            if (readOnlyProject is not null)
            {
                if (!Path.IsPathFullyQualified(readOnlyProject) || Path.GetFullPath(readOnlyProject).StartsWith(@"\\", StringComparison.Ordinal)
                    || new DriveInfo(Path.GetPathRoot(readOnlyProject)!).DriveType == DriveType.Network)

                {
                    throw new StudioXException("TOOL_SCOPE", "只读工程必须使用本机完整路径。");
                }
                var project = new DirectoryInfo(readOnlyProject);
                if (project.Parent is null || !project.Exists)

                {
                    throw new StudioXException("TOOL_SCOPE", "只读工程不能使用卷根或不存在的目录。");
                }
                GrantProjectInputs(project, token);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public WindowsBuildSandbox(string executable, string engine, string project, string build,
        IReadOnlyList<string> toolsets, IReadOnlyList<string> supportFiles, CancellationToken token)
        : this(executable, engine, project, build, toolsets, supportFiles, token, false)
    {
    }

    // 固定基址的编译器无法在本机 AppContainer 中加载。共享路径检查、临时授权和撤销，
    // 原生启动器只在现有低完整性 Job 内使用这些标识进一步限制子进程。
    internal WindowsBuildSandbox(string executable, string engine, string project, string build,
        IReadOnlyList<string> toolsets, IReadOnlyList<string> supportFiles, CancellationToken token, bool nativeCompiler,
        bool customCommands = false)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            program = Path.GetFullPath(executable);
            var root = new DirectoryInfo(project);
            output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(build));
            if (root.Parent == null || !root.Exists || !Path.IsPathFullyQualified(project) ||
                !Path.IsPathFullyQualified(build) || toolsets.Count == 0 ||
                !(output.StartsWith(root.FullName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                  output.Equals(root.FullName, StringComparison.OrdinalIgnoreCase)))

            {
                throw new StudioXException("BUILD_SCOPE", "构建路径超出本次工程范围。");
            }
            CheckParents(root);
            var destination = new DirectoryInfo(output);
            CheckParents(destination);
            var identity = WindowsFileIdentity.Read(output) ?? throw new DirectoryNotFoundException(output);
            lease = new Mutex(false, @"Global\StudioX.ToolOutput." + identity.Value, out var created);
            if (!created)
            {
                throw new StudioXException("TOOL_OUTPUT_BUSY", "另一工具正在使用输出目录：" + output);
            }

            capabilities = toolsets.Distinct(HostPlatform.PathComparer)
                .Select(path => ToolCapability.EnsureReadAccess(path, token, nativeCompiler)).ToArray();
            if (nativeCompiler)
            {
                sid = ToolCapability.RestrictionId(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
                if (customCommands)
                {
                    // 自定义命令在单独的无网络能力容器中启动。两种身份共用一次目录检查和 ACL 更新。
                    commandCapabilities = toolsets.Distinct(HostPlatform.PathComparer)
                        .Select(path => ToolCapability.EnsureReadAccess(path, token)).ToArray();
                    profile = new WindowsOfflineTool.Profile(workspace);
                    // 直接写包 SID 会阻止同一副本中的低完整性工具读取文件。用临时命名能力共享指定文件。
                    commandSid = ToolCapability.CommandAccess();
                    commandCapabilities = [.. commandCapabilities, commandSid];
                    WindowsOfflineTool.GrantStagedAccess(workspace.DirectoryPath, new SecurityIdentifier(profile.Sid), token);
                    // 系统会拒绝低完整性进程写入包的临时目录，两种身份各用自己的会话目录。
                    compilerWorkspace = new ToolWorkspace();
                }
                scratch = new OutputLabel(CompilerTemp, token);
                Grant(new DirectoryInfo(CompilerTemp), true, true, token);
            }
            else
            {
                profile = new WindowsOfflineTool.Profile(workspace);
                var package = new SecurityIdentifier(profile.Sid);
                sid = customCommands ? ToolCapability.CommandAccess() : package;
                if (customCommands)
                {
                    commandCapabilities = [.. capabilities, sid];
                }
                WindowsOfflineTool.GrantStagedAccess(workspace.DirectoryPath, package, token);
            }
            Grant(new FileInfo(engine), false, false, token);
            GrantInputs(supportFiles, token);
            if (customCommands)
            {
                generatedRoot = root.FullName;
            }
            if (!HostPlatform.PathComparer.Equals(root.FullName, output))

            {
                GrantProjectInputs(root, token);
            }
            Grant(destination, true, true, token);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private string CompilerTemp => (compilerWorkspace ?? workspace).TemporaryDirectory;

    internal void GrantCliTemporaryDirectory(string path, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        // CLI 先在本次 Job 的 TMP 目录生成 sketch_merged.cpp，再调用 ctags。
        // 该目录在 Job 结束时随 ToolWorkspace 回收，不开放其他会话或宿主 TEMP。
        if (arduino)
        {
            Grant(new DirectoryInfo(path), true, true, token);
        }
    }

    private void GrantProjectInputs(DirectoryInfo root, CancellationToken token)
    {
        // 根目录不向下继承。导入和正式构建都不向工具开放顶层仓库、凭据和工作台用户状态。
        Grant(root, false, false, token);
        foreach (var child in root.EnumerateFileSystemInfos())
        {
            if (HostPlatform.PathComparer.Equals(child.FullName, output) ||
                (generatedRoot is not null && child.Name is "sdkconfig" or "sdkconfig.old" or "dependencies.lock") ||
                child.Name.StartsWith(".", StringComparison.Ordinal) ||
                (child.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
            {
                continue;
            }
            Grant(child, child is DirectoryInfo, false, token);
        }
    }

    // IDF 配置在低完整性进程中完成，可能创建或原子替换这些文件。只在配置校验通过后
    // 按最终文件身份授权编译阶段，避免依赖上次构建的旧 ACL 或向整个工程根传播权限。
    internal void GrantConfiguredInputs(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (generatedRoot is null)
        {
            throw new InvalidOperationException();
        }
        foreach (var name in new[] { "sdkconfig", "dependencies.lock", "managed_components" })
        {
            var path = Path.Combine(generatedRoot, name);
            FileSystemInfo entry = name == "managed_components" ? new DirectoryInfo(path) : new FileInfo(path);
            if (!entry.Exists || (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
            {
                continue;
            }
            if (grants.Any(grant => HostPlatform.PathComparer.Equals(grant.Entry.FullName, path)))
            {
                continue;
            }
            Grant(entry, entry is DirectoryInfo, false, token);
        }
    }

    internal (string Stage, string Component, string Temp) CompilerAccess => scratch is not null
        ? (sid.Value, capabilities.Single().Value, CompilerTemp)
        : throw new InvalidOperationException();

    public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var validOutput = readOnly ? request.WriteDirectories is [] && string.IsNullOrEmpty(request.WorkingDirectory) :
            request.WriteDirectories is [var path] &&
            HostPlatform.PathComparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), output);
        if (profile is null || !validOutput || !HostPlatform.PathComparer.Equals(program, Path.GetFullPath(request.Executable)) ||
            request.RequiresDeviceAccess || request.RequiresUserAccess || request.IsPackageDownload)

        {
            throw new StudioXException("TOOL_MODE", "正式构建不能改变程序、输出范围或申请额外权限。");
        }
        var directory = readOnly ? output : request.WorkingDirectory;
        return WindowsOfflineTool.RunCoreAsync(workspace, request, program, directory,
            profile.Sid, null, token, commandCapabilities ?? capabilities);
    }

    private static void CheckParents(DirectoryInfo? directory)
    {
        for (; directory != null; directory = directory.Parent)

        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)

            {
                throw new StudioXException("PATH_LINK", "构建授权路径不能包含链接：" + directory.FullName);
            }
        }
    }

    private void GrantInputs(IReadOnlyList<string> inputs, CancellationToken token)
    {
        foreach (var input in inputs.Distinct(HostPlatform.PathComparer))
        {
            if (!Path.IsPathFullyQualified(input) || input.StartsWith(@"\\", StringComparison.Ordinal) ||
                new DriveInfo(Path.GetPathRoot(input)!).DriveType == DriveType.Network)

            {
                throw new StudioXException("TOOL_SCOPE", "只读输入必须使用本机完整路径：" + input);
            }
            var path = Path.GetFullPath(input);
            if (Directory.Exists(path))
            {
                var item = new DirectoryInfo(path);
                if (item.Parent is null)
                {
                    throw new StudioXException("TOOL_SCOPE", "不能授权卷根目录。");
                }
                Grant(item, false, false, token);
            }
            else
            {
                Grant(new FileInfo(path), false, false, token);
            }
        }
    }

    private void Grant(FileSystemInfo entry, bool tree, bool writable, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = entry.FullName;
        CheckParents(entry is DirectoryInfo dir ? dir : ((FileInfo)entry).Directory);
        var identity = WindowsFileIdentity.Read(path) ?? throw new FileNotFoundException(path);
        if (tree)

        {
            OutputLabel.RequireSingleLinks(path, token);
        }
        else if (entry is FileInfo)

        {
            WindowsFileIdentity.RequireSingleLink(path);
        }
        using var update = new AccessUpdate(identity, token);
        if (WindowsFileIdentity.Read(path) != identity)

        {
            throw new StudioXException("BUILD_SCOPE", "授权前路径身份改变：" + path);
        }
        var acl = Read(entry);
        var inheritance = tree ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
        AddRules(sid);
        if (commandSid is not null && !HostPlatform.PathComparer.Equals(path, CompilerTemp))

        {
            AddRules(commandSid);
        }
        grants.Push((entry, identity, tree));
        Write(entry, acl);

        void AddRules(SecurityIdentifier identitySid)
        {
            if (writable)
            {
                // 输出根自身不可删除或改权限，子项可覆盖和删除，支持 Ninja 增量构建与 CMake --fresh。
                acl.AddAccessRule(new FileSystemAccessRule(identitySid, FileSystemRights.ReadAndExecute | FileSystemRights.Write,
                    AccessControlType.Allow));
                acl.AddAccessRule(new FileSystemAccessRule(identitySid, FileSystemRights.Modify, inheritance,
                    PropagationFlags.InheritOnly, AccessControlType.Allow));
            }
            else

            {
                acl.AddAccessRule(new FileSystemAccessRule(identitySid, FileSystemRights.ReadAndExecute, inheritance,
                                    PropagationFlags.None, AccessControlType.Allow));
            }
        }
    }

    private static FileSystemSecurity Read(FileSystemInfo entry) => entry is DirectoryInfo directory
        ? directory.GetAccessControl(AccessControlSections.Access)
        : ((FileInfo)entry).GetAccessControl(AccessControlSections.Access);

    private static void Write(FileSystemInfo entry, FileSystemSecurity acl)
    {
        if (entry is DirectoryInfo directory)
        {
            directory.SetAccessControl((DirectorySecurity)acl);
        }
        else
        {
            ((FileInfo)entry).SetAccessControl((FileSecurity)acl);
        }
    }

    // 两个工程可能同时使用相同的 Ninja。只对 ACL 读改写加互斥，实际构建仍可并发。
    private sealed class AccessUpdate : IDisposable
    {
        private readonly Mutex mutex;

        internal AccessUpdate(WindowsFileIdentity identity, CancellationToken token)
        {
            mutex = new Mutex(false, @"Global\StudioX.BuildGrant." + identity.Value);
            try
            {
                while (!mutex.WaitOne(100))
                {
                    token.ThrowIfCancellationRequested();
                }
            }
            catch (AbandonedMutexException)
            { /* 前一进程异常退出，已取得锁，需从磁盘重新读取。 */
            }
            catch
            {
                mutex.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        List<Exception>? failures = null;
        try
        {
            while (grants.TryPop(out var grant))
            {
                try
                {
                    var entry = grant.Entry;
                    using var update = new AccessUpdate(grant.Identity, CancellationToken.None);
                    var actual = WindowsFileIdentity.Read(entry.FullName);
                    if (actual is null)
                    {
                        continue;
                    }
                    if (actual != grant.Identity)

                    {
                        throw new StudioXException("BUILD_SCOPE", "构建期间文件身份改变：" + entry.FullName);
                    }
                    entry.Refresh();
                    CheckParents(entry is DirectoryInfo dir ? dir : ((FileInfo)entry).Directory);
                    if (grant.Tree && HostPlatform.PathComparer.Equals(entry.FullName, output))

                    {
                        OutputLabel.RequireSingleLinks(output, CancellationToken.None);
                    }
                    // 保留并发写入的其他权限，只撤回本次随机 SID。
                    var acl = Read(entry);
                    acl.PurgeAccessRules(sid);
                    if (commandSid is not null)
                    {
                        acl.PurgeAccessRules(commandSid);
                    }
                    Write(entry, acl);
                }
                catch (Exception error)
                {
                    (failures ??= []).Add(error);
                }
            }
        }
        finally
        {
            lease?.Dispose();
            try
            {
                profile?.Dispose();
            }
            finally
            {
                try
                {
                    scratch?.Dispose();
                }
                finally
                {
                    try
                    {
                        compilerWorkspace?.Dispose();
                    }
                    finally
                    {
                        workspace.Dispose();
                    }
                }
            }
        }
        if (failures != null)

        {
            throw new StudioXException("BUILD_SCOPE", "无法完整撤销构建目录权限：" + failures[0].Message, new AggregateException(failures));
        }
    }
}
