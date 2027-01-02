namespace StudioX.Application.Updates;

using System.Security.Cryptography;
using System.Text;
using StudioX.Foundation;
using StudioX.Updater;
using static StudioX.Updater.UpdateFiles;

/// <summary>只从已安装的 MCP 宿主准备一个固定的、独立于安装目录的运行区。</summary>
internal sealed class RestartWorkerFiles : IDisposable
{
    private const string Prefix = "runtime/mcp-host/";
    internal const string Entry = "StudioX.Cli.exe";
    private readonly List<FileStream> pins = [];
    private readonly Mutex lease;
    internal string DirectoryPath
    {
        get;
    }
    internal string Executable => At(DirectoryPath, Entry);

    private RestartWorkerFiles(string updates, bool attach)
    {
        DirectoryPath = At(Root(updates), "worker");
        var name = @"Global\MCUStudioX.Restart." + Hash(Encoding.UTF8.GetBytes(DirectoryPath.ToUpperInvariant()));
        if (attach)
        {
            lease = Mutex.OpenExisting(name);
            return;
        }
        lease = new Mutex(false, name, out var created);
        if (created)
        {
            return;
        }
        lease.Dispose();
        throw new IOException("另一项重启更新尚未结束。");
    }

    internal static RestartWorkerFiles Prepare(string root, string updatesDirectory, CancellationToken token) =>
        Open(root, updatesDirectory, false, token);

    internal static RestartWorkerFiles Attach(string root, string updatesDirectory) =>
        Open(root, updatesDirectory, true, CancellationToken.None);

    private static RestartWorkerFiles Open(string root, string updates, bool attach, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        root = Root(root);
        var files = new RestartWorkerFiles(updates, attach);
        try
        {
            files.Verify(root, updates, attach, token);
            return files;
        }
        catch
        {
            files.Dispose();
            throw;
        }
    }

    private void Verify(string root, string updates, bool attach, CancellationToken token)
    {
        if (DirectoryPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            root.StartsWith(DirectoryPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            root.Equals(DirectoryPath, StringComparison.OrdinalIgnoreCase))

        {
            throw new IOException("独立更新进程不得与安装目录重叠。");
        }
        var index = new ReleaseBaseline(root).Manifest;
        var source = Root(At(root, "runtime/mcp-host"));
        var names = index.Paths.Where(p => p.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(p => p[Prefix.Length..]).ToHashSet(StringComparer.Ordinal);
        foreach (var required in new[] { Entry, "StudioX.Cli.dll", "StudioX.Cli.deps.json", "StudioX.Cli.runtimeconfig.json",
            "StudioX.Application.dll", "StudioX.Foundation.dll", "System.Private.CoreLib.dll", "coreclr.dll", "hostfxr.dll", "hostpolicy.dll" })

        {
            if (!names.Contains(required))
            {
                throw new InvalidDataException($"命令行宿主不完整。{required}");
            }
        }
        foreach (var name in names)
        {
            if (name is not (Entry or "createdump.exe" or "StudioX.Cli.deps.json" or "StudioX.Cli.runtimeconfig.json") &&
                !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))

            {
                throw new InvalidDataException($"无法确认命令行宿主依赖。{name}");
            }
            if (CanReplace(name) && index.Digest(name) != index.Digest(Prefix + name))

            {
                throw new InvalidDataException($"桌面与命令行宿主模块不一致。{name}");
            }
        }

        // 不复制调试转储工具，不带入其他可执行文件、搜索子目录或未列入清单的配置。
        CheckDirectory(source, names, source: true);
        names.Remove("createdump.exe");
        if (!attach)
        {
            Directory.CreateDirectory(DirectoryPath);
        }
        CheckDirectory(Root(DirectoryPath), names);
        foreach (var name in names)
        {
            token.ThrowIfCancellationRequested();
            var expected = index.Digest(Prefix + name);
            var target = At(DirectoryPath, name);
            if (!attach)
            {
                using var input = Pin(At(source, name), expected);
                if (!File.Exists(target) || HashFile(target) != expected)
                {
                    // 旧文件可能由上次安装留下。只原子替换已知文件，从不向旧文件原地写入。
                    var temporary = At(updates, $"worker-{Guid.NewGuid():N}.tmp");
                    try
                    {
                        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))

                        {
                            input.CopyTo(output);
                        }
                        RequireHash(temporary, expected);
                        File.Move(temporary, target, overwrite: true);
                    }
                    finally
                    {
                        File.Delete(temporary);
                    }
                }
            }
            // 交接时两端同时持有只读句柄，防止已核对的程序在加载前被改写。
            pins.Add(Pin(target, expected));
        }
        CheckDirectory(Root(DirectoryPath), names);
    }

    private static void CheckDirectory(string directory, HashSet<string> expected, bool source = false)
    {
        foreach (var file in Directory.EnumerateFileSystemEntries(directory))
        {
            var name = Path.GetFileName(file);
            var path = At(directory, name);
            // 语言资源目录及随附说明、符号文件不参与启动。只允许它们留在来源目录，独立副本严格封闭。
            if (source && (Directory.Exists(path) || Path.GetExtension(name).ToLowerInvariant() is ".txt" or ".xml" or ".pdb" or ".md"))

            {
                continue;
            }
            if (!expected.Contains(name) || !File.Exists(path))

            {
                throw new InvalidDataException($"更新宿主含清单外文件或目录。{name}");
            }
            WindowsFileIdentity.RequireSingleLink(file);
        }
    }

    private static FileStream Pin(string path, string expected)
    {
        var file = File.OpenRead(path);
        try
        {
            WindowsFileIdentity.RequireSingleLink(path);
            if (file.Length > MaxFile || Convert.ToHexStringLower(SHA256.HashData(file)) != expected)

            {
                throw new InvalidDataException($"更新宿主摘要不匹配。{Path.GetFileName(path)}");
            }
            file.Position = 0;
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var file in pins)
        {
            file.Dispose();
        }
        lease.Dispose();
    }
}
