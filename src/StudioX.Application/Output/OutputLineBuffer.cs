namespace StudioX.Application.Output;

using System.Text;

/// <summary>合流输出块按行呈现，支持跨块 CRLF；原始分流工具日志仍由构建引擎保留。</summary>
public sealed class OutputLineBuffer
{
    private const int MaximumLineLength = 65536;
    private readonly StringBuilder pending = new();
    private bool afterCarriageReturn;

    public IReadOnlyList<string> Append(string chunk) => AppendChunk(chunk.AsSpan());

    public IReadOnlyList<string> AppendChunk(ReadOnlySpan<char> rest)
    {
        List<string>? lines = null;
        while (!rest.IsEmpty)
        {
            if (afterCarriageReturn && rest[0] == '\n')
            {
                afterCarriageReturn = false;
                rest = rest[1..];
                continue;
            }
            // 只扫描剩余容量，避免极长的无换行输出被反复扫描。完整行不经过拼接缓冲。
            var part = rest[..Math.Min(rest.Length, MaximumLineLength - pending.Length)];
            var end = part.IndexOfAny('\r', '\n');
            if (end < 0 && part.Length + pending.Length < MaximumLineLength)
            {
                afterCarriageReturn = false;
                pending.Append(part);
                break;
            }
            var length = end < 0 ? part.Length : end;
            lines ??= [];
            if (pending.Length == 0)
            {
                lines.Add(part[..length].ToString());
            }
            else
            {
                lines.Add(pending.Append(part[..length]).ToString());
                pending.Clear();
            }
            afterCarriageReturn = end >= 0 && part[end] == '\r';
            rest = rest[(end < 0 ? length : end + 1)..];
        }
        return lines ?? [];
    }

    public string? Flush()
    {
        if (pending.Length == 0)
        {
            return null;
        }
        var text = pending.ToString();
        pending.Clear();
        return text;
    }
}
