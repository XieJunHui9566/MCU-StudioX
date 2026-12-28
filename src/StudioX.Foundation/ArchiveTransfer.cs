namespace StudioX.Foundation;

using System.Security.Cryptography;

/// <summary>一个归档的条目顺序复用同一块缓冲区，在写入前检查实际展开长度。</summary>
public sealed class ArchiveTransfer
{
    private readonly byte[] buffer = new byte[64 * 1024];

    public async ValueTask<long> CopyAsync(Stream source, Stream target, long limit, string limitCode,
        CancellationToken token, IncrementalHash? hash)
    {
        long written = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = await source.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0)
            {
                return written;
            }
            if (count > limit - written)
            {
                throw new StudioXException(limitCode, "归档数据超过声明长度。");
            }
            hash?.AppendData(buffer, 0, count);
            await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            written += count;
        }
    }
}
