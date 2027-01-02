namespace StudioX.Updater;

using System.Text;
using System.Text.Json;
using static UpdateFiles;

/// <summary>只索引宿主及文档。仅替换等长的摘要，保留原清单的排序、换行、编码和其余所有条目。</summary>
internal sealed class ReleaseIndex
{
    private readonly byte[] content;
    private readonly Dictionary<string, (string Digest, int Offset)> positions = new(StringComparer.Ordinal);
    internal string Fingerprint
    {
        get;
    }

    internal ReleaseIndex(byte[] bytes)
    {
        content = bytes;
        Fingerprint = Hash(bytes);
        int start = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        var json = new Utf8JsonReader(bytes.AsSpan(start));
        if (!json.Read() || json.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("无效的发行文件清单。");
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
        {
            var name = json.GetString()!;
            if (!json.Read() || json.TokenType != JsonTokenType.String || json.ValueIsEscaped || json.ValueSpan.Length != 64 ||
                !json.ValueSpan.ContainsOnlyHex() || !names.Add(name) || names.Count > 1_000_000)

            {
                throw new InvalidDataException($"发行清单含有无效或重复条目。{name}");
            }
            if (IsHostFile(name) || CanReplace(name))

            {
                positions.Add(name, (json.GetString()!, checked((int)json.TokenStartIndex + start + 1)));
            }
        }
        if (json.TokenType != JsonTokenType.EndObject || json.Read())
        {
            throw new JsonException("发行清单不完整。");
        }
    }

    private static bool IsHostFile(string name)
    {
        var slash = name.LastIndexOf('/');
        if (slash >= 0 && !name.AsSpan(0, slash).SequenceEqual("runtime/mcp-host") &&
            !name.AsSpan(0, slash).SequenceEqual("runtime/plugin-host"))
        {
            return false;
        }
        return name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase);
    }

    internal IEnumerable<string> Paths => positions.Keys;
    internal string Digest(string name) => positions.TryGetValue(name, out var item)
        ? item.Digest : throw new InvalidDataException($"安装清单中没有 {name}，请使用完整安装包。");

    internal byte[] Patch(UpdateFile[] files)
    {
        var next = content.ToArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in files)
        {
            if (!CanReplace(item.Path) || !seen.Add(item.Path) || Digest(item.Path) != item.Before ||
                item.Before == item.After || item.After.Length != 64 || item.After.Any(c => !char.IsAsciiHexDigitLower(c)))

            {
                throw new InvalidDataException($"不允许更新或基线不匹配。{item.Path}");
            }
            Encoding.ASCII.GetBytes(item.After, next.AsSpan(positions[item.Path].Offset, 64));
        }
        if (!seen.Contains(Release) || seen.Count < 2)
        {
            throw new InvalidDataException("缺少更新条目或发行元数据。");
        }
        return next;
    }
}

internal static class DigestEncoding
{
    internal static bool ContainsOnlyHex(this ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes)

        {
            if (!char.IsAsciiHexDigitLower((char)value))
            {
                return false;
            }
        }
        return true;
    }
}
