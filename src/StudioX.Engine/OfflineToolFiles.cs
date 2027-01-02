namespace StudioX.Engine;

using System.Buffers;
using System.Reflection.PortableExecutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using StudioX.Foundation;

/// <summary>在调用方的工具租约内，仅暂存当前命令和它的组件内依赖。</summary>
[SupportedOSPlatform("windows")]
internal static class OfflineToolFiles
{
    internal static bool RequiresFixedBase(Stream image)
    {
        using var pe = new PEReader(image, PEStreamOptions.LeaveOpen);
        return (pe.PEHeaders.CoffHeader.Characteristics & Characteristics.RelocsStripped) != 0;
    }

    internal static async Task StagePythonLibraryAsync(ToolWorkspace work, ResolvedToolset tools, string program,
        CancellationToken token)
    {
        // 嵌入式 Python（包括部分 GDB）从程序旁加载压缩标准库和搜索路径声明。
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(program)!, "python*"))
        {
            if (Path.GetExtension(file).ToLowerInvariant() is ".zip" or "._pth")

            {
                await StageFileAsync(work, tools, file, token).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<string> StageAsync(ToolWorkspace work, ResolvedToolset tools, string executable,
        CancellationToken token)
    {
        var program = await StageFileAsync(work, tools, executable, token).ConfigureAwait(false);
        // 每次只查看可执行文件所在目录。根据已校验副本的 PE 导入表选择 DLL，
        // 不从进程 PATH 搜索，也不把 Git、交叉编译器旁的全部插件和库交给工具。
        var candidates = Directory.EnumerateFiles(Path.GetDirectoryName(executable)!, "*.dll")
            .ToDictionary(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        pending.Enqueue(program);
        while (candidates.Count > 0 && pending.TryDequeue(out var image))
        {
            token.ThrowIfCancellationRequested();
            foreach (var name in Imports(image))
            {
                if (candidates.Remove(name, out var path))

                {
                    pending.Enqueue(await StageFileAsync(work, tools, path, token).ConfigureAwait(false));
                }
            }
        }
        return program;
    }

    private static IEnumerable<string> Imports(string image)
    {
        using var stream = File.OpenRead(image);
        using var pe = new PEReader(stream);
        var table = pe.PEHeaders.PEHeader?.ImportTableDirectory ?? default;
        if (table.RelativeVirtualAddress == 0)
        {
            yield break;
        }
        var bytes = pe.GetSectionData(table.RelativeVirtualAddress);
        // IMAGE_IMPORT_DESCRIPTOR 共 20 字节。名称只能匹配已枚举的文件，不能作为路径打开。
        for (var offset = 0; offset <= Math.Min(table.Size, bytes.Length) - 20; offset += 20)
        {
            var address = bytes.GetReader(offset + 12, 4).ReadInt32();
            if (address == 0)
            {
                yield break;
            }
            var name = pe.GetSectionData(address);
            var reader = name.GetReader(0, Math.Min(256, name.Length));
            int end = reader.IndexOf(0);
            if (end > 0)
            {
                yield return reader.ReadUTF8(end);
            }
        }
    }

    internal static async Task<string> StageFileAsync(ToolWorkspace work, ResolvedToolset tools, string path,
        CancellationToken token)
    {
        var relative = Path.GetRelativePath(tools.RootDirectory, path).Replace('\\', '/');
        var source = PathBoundary.Resolve(tools.RootDirectory, relative);
        if (!tools.Manifest.Sha256.TryGetValue(relative, out var expected))

        {
            throw new StudioXException("TOOL_HASH", "组件清单缺少离线工具文件：" + relative);
        }
        var destination = PathBoundary.Resolve(work.DirectoryPath, "tool/" + relative);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await CopyVerifiedAsync(source, destination, expected, token).ConfigureAwait(false);
        return destination;
    }

    internal static async Task CopyVerifiedAsync(string source, string destination, string? expected, CancellationToken token,
        string errorCode = "TOOL_HASH")
    {
        // 写入独占的新文件，同时核对同一批字节，避免为校验再读整份副本。
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
            {
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))

            {
                throw new StudioXException(errorCode, "离线工具副本与清单不一致：" + source);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
