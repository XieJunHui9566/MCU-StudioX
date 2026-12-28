namespace StudioX.Application;

using System.Buffers;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using StudioX.Engine;
using StudioX.Foundation;

public sealed partial class ProjectFileService(Editing.LocalHistoryService? history = null)
{
    public IReadOnlyList<ProjectEntry> List(string project, string relativeDirectory = "", CancellationToken token = default)
        => Enumerate(project, relativeDirectory, token).OrderByDescending(item => item.IsDirectory)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public Task<IReadOnlyList<ProjectEntry>> ListAsync(string project, string relativeDirectory = "", CancellationToken token = default)
        => Task.Run(() => List(project, relativeDirectory, token), token);

    // 递归发现只需逐项读取；不为每个目录排序，也不在大目录中延迟响应取消。
    public IEnumerable<ProjectEntry> Enumerate(string project, string relativeDirectory = "", CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var directory = relativeDirectory.Length == 0 ? Path.GetFullPath(project) : PathBoundary.Resolve(project, relativeDirectory);
        // 工程树和快速打开只需名称与属性，避免为每个 SDK 头文件分配 FileInfo 及完整绝对路径。
        var entries = new FileSystemEnumerable<ProjectEntry>(directory, (ref FileSystemEntry item) =>
        {
            var name = item.FileName.ToString();
            var relative = relativeDirectory.Length == 0 ? name : relativeDirectory + "/" + name;
            return new(name, relative, item.IsDirectory, (item.Attributes & FileAttributes.ReparsePoint) != 0);
        }, new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
        foreach (var item in entries)
        {
            token.ThrowIfCancellationRequested();
            if (item.Name == ".git" || item.Name.StartsWith(".studiox-copy-", StringComparison.Ordinal) || item.Name.StartsWith(".studiox-rename-", StringComparison.Ordinal))
            {
                continue;
            }
            yield return item;
        }
    }

    public async Task<SourceDocument> ReadAsync(string project, string relativePath, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var path = PathBoundary.Resolve(project, relativePath);
        // 从同一句柄取得长度和内容，避免检查大小后文件被替换导致无界分配。
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
        var length = input.Length;
        if (length > 4 * 1024 * 1024)
        {
            throw new StudioXException("EDITOR_FILE_SIZE", "当前编辑器支持不超过 4 MiB 的文本文件。");
        }
        var buffer = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            await input.ReadExactlyAsync(buffer.AsMemory(0, (int)length), token).ConfigureAwait(false);
            if (input.Length != length)
            {
                throw new StudioXException("EDITOR_FILE_CHANGED", "读取期间磁盘文件发生变化，请重新打开文件。");
            }
            return Decode(path, relativePath, buffer.AsSpan(0, (int)length), token);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static SourceDocument Decode(string path, string relativePath, ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        // 按 BOM 保留编码；无 BOM 仅接受严格 UTF-8，防止保存时悄悄替换原始字节。
        Encoding encoding = new UTF8Encoding(false, true);
        var offset = 0;
        if (bytes is [0xef, 0xbb, 0xbf, ..])
        {
            encoding = new UTF8Encoding(true, true);
            offset = 3;
        }
        else if (bytes is [0xff, 0xfe, ..])
        {
            encoding = new UnicodeEncoding(false, true, true);
            offset = 2;
        }
        else if (bytes is [0xfe, 0xff, ..])
        {
            encoding = new UnicodeEncoding(true, true, true);
            offset = 2;
        }
        string text;
        try
        {
            text = encoding.GetString(bytes[offset..]);
        }
        catch (DecoderFallbackException)
        {
            throw new StudioXException("EDITOR_ENCODING", "文件不是 UTF-8 / 带 BOM 的 UTF-16 文本，暂不支持此编码。");
        }
        EditorTextSafety.Validate(text, token);
        var managed = CMakeGenerator.IsManagedFile(relativePath, text) || Ag32SystemSupport.IsManagedFile(relativePath, text);
        return new(relativePath, text, encoding, Convert.ToHexString(SHA256.HashData(bytes)), managed || (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0,
            managed ? "只读 · 系统生成文件；AG32 引脚和时钟请通过引脚分配页面修改，构建配置请修改根目录 CMakeLists.txt" : null);
    }

    internal static byte[] Encode(Encoding encoding, string text)
    {
        var preamble = encoding.Preamble;
        var bytes = new byte[checked(preamble.Length + encoding.GetByteCount(text))];
        preamble.CopyTo(bytes);
        encoding.GetBytes(text, bytes.AsSpan(preamble.Length));
        return bytes;
    }

    internal Task<SourceDocument> CreateTextAsync(string project, string path, string text, CancellationToken token)
    {
        _ = NewEntryPath(project, ParentDirectory(path), Path.GetFileName(path));
        // 直接按“文件必须不存在”发布完整内容，不能先创建空文件再读回并覆盖。
        return SaveAsync(project, new(path, "", new UTF8Encoding(false, true), "", false, IsMissing: true), text, token);
    }

    public async Task<SourceDocument> SaveAsync(string project, SourceDocument document, string text, CancellationToken token = default)
    {
        if (document.IsReadOnly)
        {
            throw new StudioXException("EDITOR_READ_ONLY", "此文件为只读文件。");
        }
        EditorTextSafety.Validate(text, token);
        var path = PathBoundary.Resolve(project, document.RelativePath);
        var bytes = Encode(document.Encoding, text);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        if (history is not null)
        {
            await history.CaptureAsync(project, document.RelativePath, document.Text, "保存前", token);
        }
        try
        {
            if (document.IsMissing)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            }
            await File.WriteAllBytesAsync(temporary, bytes, token);
            if (document.IsMissing)
            {
                token.ThrowIfCancellationRequested();
                // 恢复已删除文件只能创建，不能覆盖在恢复期间重新出现的文件。
                File.Move(temporary, path, overwrite: false);
            }
            else
            {
                // 外部程序可能已将文件替换为大型二进制；只需流式核对原内容，移动前释放句柄。
                await using (var disk = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous))
                {
                    if (Convert.ToHexString(await SHA256.HashDataAsync(disk, token).ConfigureAwait(false)) != document.DiskHash)
                    {
                        throw new StudioXException("EDITOR_FILE_CHANGED", "磁盘文件已被其他程序修改，未覆盖。请保留当前修改后重新打开文件。");
                    }
                }
                token.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: true);
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
        return document with
        {
            Text = text,
            IsMissing = false,
            DiskHash = Convert.ToHexString(SHA256.HashData(bytes))
        };
    }
}
