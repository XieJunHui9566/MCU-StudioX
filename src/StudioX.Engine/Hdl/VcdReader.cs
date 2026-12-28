namespace StudioX.Engine.Hdl;

using System.Globalization;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>有界读取 VCD 标量、总线、别名及 X/Z；超限或格式错误明确报错，不返回伪完整波形。</summary>
public static class VcdReader
{
    internal const int MaximumMiB = 512;
    internal const int MaximumBytes = MaximumMiB * 1024 * 1024;

    public static HdlWaveform Read(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(path);
        if (stream.Length > MaximumBytes)
        {
            throw WaveLimit($"VCD 超过 {MaximumMiB} MiB");
        }
        using var reader = new StreamReader(stream, bufferSize: 65536);
        var tokens = new TokenReader(reader, token);
        var budget = new HdlWaveChanges.Budget();
        var scopes = new List<string>();
        var signals = new List<(string Name, int Width, string Id, (string, int, int)? Range)>();
        var changes = new Dictionary<string, HdlWaveChanges>(StringComparer.Ordinal);
        decimal scale = 1;
        long tick = 0;
        var header = false;
        var ids = changes.GetAlternateLookup<ReadOnlySpan<char>>();
        while (tokens.TryRead(out var word))
        {
            if (word is "$enddefinitions")
            {
                header = true;
                continue;
            }
            if (word is "$dumpvars" or "$dumpon" or "$dumpoff" or "$dumpall" or "$end")
            {
                continue;
            }
            if (word[0] == '$')
            {
                var directive = word.ToString();
                var fields = new List<string>();
                while (true)
                {
                    if (!tokens.TryRead(out var field))
                    {
                        throw Error("VCD 指令缺少 $end。");
                    }
                    if (field is "$end")
                    {
                        break;
                    }
                    if (directive is "$var" or "$scope" or "$timescale")
                    {
                        fields.Add(field.ToString());
                    }
                }
                var body = fields.ToArray();
                switch (directive)
                {
                    case "$scope" when body.Length >= 2:
                        scopes.Add(body[1]);
                        break;
                    case "$upscope" when scopes.Count > 0:
                        scopes.RemoveAt(scopes.Count - 1);
                        break;
                    case "$timescale":
                        var match = Regex.Match(string.Concat(body), @"\A(1|10|100)(s|ms|us|ns|ps|fs)\z");
                        if (!match.Success)
                        {
                            throw Error("不支持的 VCD 时间单位。");
                        }
                        scale = decimal.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * (match.Groups[2].Value switch
                        {
                            "s" => 1000000000m,
                            "ms" => 1000000m,
                            "us" => 1000m,
                            "ns" => 1m,
                            "ps" => .001m,
                            _ => .000001m
                        });
                        break;
                    case "$var" when body.Length >= 4:
                        if (body[0] is "real" or "realtime" or "string")
                        {
                            break;
                        }
                        if (!int.TryParse(body[1], out var width) || width is < 1 or > 4096)

                        {
                            throw Error("VCD 数字信号位宽须在 1 至 4096 位之间。");
                        }
                        if (signals.Count >= 16384)
                        {
                            throw WaveLimit("VCD 超过 16384 条数字信号");
                        }
                        var name = string.Join('.', scopes.Append(string.Concat(body[3..])));
                        // 转义标识符本身可含方括号，只有独立的范围标记才能解释为其下标。
                        var hasRange = body.Length > 4 || !body[3].StartsWith('\\');
                        var range = hasRange && width > 1 ? ParseRange(name, width) : null;
                        signals.Add((name, width, body[2], range));
                        if (!changes.TryGetValue(body[2], out var table))

                        {
                            changes.Add(body[2], new(width, budget));
                        }
                        else if (table.Width != width)

                        {
                            throw Error("VCD 同一信号编号的位宽不一致。");
                        }
                        break;
                }
                continue;
            }
            if (!header)
            {
                throw Error("VCD 缺少完整信号定义。");
            }
            if (word[0] == '#')
            {
                if (!long.TryParse(word[1..], out var next) || next < tick)
                {
                    throw Error("VCD 时间戳无效或倒退。");
                }
                tick = next;
                continue;
            }
            var vector = word[0] is 'b' or 'B' or 'r' or 'R' or 's' or 'S';
            var id = word[1..];
            if (vector)
            {
                if (!tokens.TryRead(out id))
                {
                    throw Error("VCD 数值缺少信号编号。");
                }
                if (word[0] is not ('b' or 'B'))
                {
                    continue;
                }
            }
            if (!ids.TryGetValue(id, out var events))

            {
                throw Error("VCD 包含未定义的数字信号编号。");
            }
            events.Append(tick, vector ? word[1..] : word[..1]);
        }
        if (!header || signals.Count == 0)
        {
            throw Error("VCD 中没有可显示的数字信号。");
        }
        return new(scale, tick, signals.Select(signal => new HdlWaveSignal(signal.Name, signal.Width, changes[signal.Id])
        {
            DeclaredRange = signal.Range
        }).ToArray());
    }

    private static (string, int, int)? ParseRange(string name, int width)
    {
        var start = name.LastIndexOf('[');
        if (start < 0 || !name.EndsWith(']'))
        {
            return null;
        }
        var range = name.AsSpan(start + 1, name.Length - start - 2);
        var colon = range.IndexOf(':');
        if (colon < 0 || !int.TryParse(range[..colon], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var left) ||
            !int.TryParse(range[(colon + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var right) ||
            Math.Abs((long)left - right) + 1 != width)
        {
            return null;
        }
        return (name[..start], left, right);
    }

    private static StudioXException Error(string message) => new("HDL_VCD", message);
    internal static StudioXException WaveLimit(string reason) => new("HDL_SIM_WAVE_LIMIT",
        reason + "。请用「选择信号」只记录需要观察的低频信号，或缩短仿真时间。");

    // 交替使用两块缓冲区，跨块的向量值在读取下一项信号编号时仍然有效。
    private sealed class TokenReader(StreamReader reader, CancellationToken token)
    {
        private char[] buffer = new char[65536];
        private char[] spare = new char[65536];
        private int position;
        private int length;
        private bool eof;

        internal bool TryRead(out ReadOnlySpan<char> word)
        {
            var swapped = false;
            while (true)
            {
                while (position < length && char.IsWhiteSpace(buffer[position]))
                {
                    position++;
                }
                var start = position;
                while (position < length && !char.IsWhiteSpace(buffer[position]))
                {
                    position++;
                }
                if (position < length || eof)
                {
                    word = buffer.AsSpan(start, position - start);
                    return !word.IsEmpty;
                }
                token.ThrowIfCancellationRequested();
                position -= start;
                if (position == buffer.Length)
                {
                    throw Error("VCD 中的单个标识或数值过长。");
                }
                // 同一次读取即使跨过多个空白块，也不能覆盖上一次返回的向量值。
                var target = swapped ? buffer : spare;
                buffer.AsSpan(start, position).CopyTo(target);
                if (!swapped)
                {
                    (spare, buffer) = (buffer, spare);
                }
                swapped = true;
                var read = reader.ReadBlock(buffer.AsSpan(position));
                length = position + read;
                eof = length < buffer.Length;
                position = 0;
            }
        }
    }
}
