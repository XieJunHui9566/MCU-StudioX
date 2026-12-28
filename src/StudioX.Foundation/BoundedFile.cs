namespace StudioX.Foundation;

/// <summary>先按已打开文件的长度检查上限，只为实际内容分配空间。读取中长度变化时拒绝部分结果。</summary>
public static class BoundedFile
{
    public static async Task<byte[]> ReadAllBytesAsync(string path, long limit, string errorCode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
        var length = input.Length;
        if (length > limit || length > Array.MaxLength)
        {
            throw new StudioXException(errorCode, "文件超过读取大小限制：" + path);
        }
        var bytes = new byte[(int)length];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        // 同一文件句柄检查 EOF，防止并发追加后仍使用旧前缀。
        if (await input.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0)
        {
            throw new StudioXException(errorCode, "读取期间文件长度发生变化：" + path);
        }
        return bytes;
    }
}
