namespace StudioX.Engine.Pic;

using System.Runtime.Versioning;
using System.Security.Cryptography;
using StudioX.Foundation;

/// <summary>保留厂商的选项处理和工具链，隔离构建只适配 XC8 4.00 的响应文件传递。</summary>
[SupportedOSPlatform("windows")]
internal sealed class PicCompilerScope : IDisposable
{
    private readonly ToolWorkspace workspace = new();
    private readonly List<FileStream> leases = [];
    private readonly PicToolDrive? drive;

    internal PicCompilerScope(ResolvedToolset tools, Dictionary<string, string> environment, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            const string compiler = "xc8/bin/xc8-cc.exe", support = "xc8/bin/deviceSupport.xml";
            const string driver = "xc8/pic/bin/driver.exe";
            if (tools.Manifest.Executables.GetValueOrDefault("xc8-cc") != compiler ||
                !tools.Manifest.Sha256.ContainsKey(driver))

            {
                throw new StudioXException("PIC_TOOLS", "不支持当前 XC8 的编译器布局。");
            }
            // 只暂存命令行前端和器件索引。正式驱动、编译器、头文件及库仍由锁定组件提供。
            var cc = Stage(compiler, tools);
            var index = Stage(support, tools);
            using var adapter = typeof(PicCompilerScope).Assembly.GetManifestResourceStream("StudioX.Engine.Pic.PicXc8Args.exe")
                ?? throw new StudioXException("PIC_TOOLS", "缺少 XC8 容器响应文件适配器。");
            var helper = Stage(driver, adapter, SHA256.HashData(adapter));
            // Ninja 用 FindFirstFileEx 检查 DEPENDS，XC8 也会枚举私有驱动目录。
            // 仅授权这两条私有目录路径和三个文件，组件和源码的上级目录不参与授权。
            Files = [Path.Combine(workspace.DirectoryPath, "xc8"), Path.GetDirectoryName(cc)!,
                Path.Combine(workspace.DirectoryPath, "xc8", "pic"), Path.GetDirectoryName(helper)!, cc, index, helper];
            Compiler = WindowsToolPath.Compatible(cc);
            drive = new PicToolDrive(tools.RootDirectory, token);
            environment["STUDIOX_PIC_DRIVER"] = Path.Combine(drive.Root, driver.Replace('/', '\\'));
            environment["PATH"] = Path.GetDirectoryName(Compiler)! + Path.PathSeparator + environment["PATH"];
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal string[] Files
    {
        get;
    }
    internal string Compiler
    {
        get;
    }

    private string Stage(string relative, ResolvedToolset tools)
    {
        if (!tools.Manifest.Sha256.TryGetValue(relative, out var digest))

        {
            throw new StudioXException("PIC_TOOLS", "XC8 组件缺少编译资源：" + relative);
        }
        using var input = File.OpenRead(PathBoundary.Resolve(tools.RootDirectory, relative));
        return Stage(relative, input, Convert.FromHexString(digest));
    }

    private string Stage(string relative, Stream source, byte[] digest)
    {
        var file = PathBoundary.Resolve(workspace.DirectoryPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        source.Position = 0;
        using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))

        {
            source.CopyTo(output);
        }
        var lease = File.OpenRead(file);
        leases.Add(lease);
        if (!SHA256.HashData(lease).AsSpan().SequenceEqual(digest))

        {
            throw new StudioXException("TOOL_HASH", "XC8 编译资源与已校验的内容不符：" + relative);
        }
        return file;
    }

    public void Dispose()
    {
        try
        {
            drive?.Dispose();
        }
        finally
        {
            foreach (var lease in leases)
            {
                lease.Dispose();
            }
            workspace.Dispose();
        }
    }
}
