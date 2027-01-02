namespace StudioX.Extensions;

using System.Text;

/// <summary>逐块解码持久插件管道。字节流由创建进程或打开标准输入的一方管理。</summary>
internal sealed class PluginPipeReader(Stream input) : TextReader
{
    private const int BlockSize = 4096;
    private readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    private readonly byte[] bytes = new byte[BlockSize];
    private readonly char[] characters = new char[Encoding.UTF8.GetMaxCharCount(BlockSize)];
    private int offset;
    private int end;
    private bool first = true;
    private bool eof;

    public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return 0;
        }
        // StreamReader 在刚好读满内部字节缓冲时可能继续等待下一次写入。
        // 请求方在等本行响应，不能等下一帧才把已经读到的换行交给行读取器。
        while (offset == end && !eof)
        {
            var count = await input.ReadAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
            eof = count == 0;
            end = decoder.GetChars(bytes.AsSpan(0, count), characters, flush: eof);
            offset = 0;
            if (first && end > 0)
            {
                first = false;
                if (characters[0] == '\uFEFF')
                {
                    offset++;
                }
            }
        }
        var copied = Math.Min(buffer.Length, end - offset);
        characters.AsMemory(offset, copied).CopyTo(buffer);
        offset += copied;
        return copied;
    }
}
