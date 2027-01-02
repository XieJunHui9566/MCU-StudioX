namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;
using Edit = LegacyMdkSourceCopy.Edit;

/// <summary>GIF 调色板已存放原生 RGB565 值。保留紧凑结构体的对齐信息，不把成员地址当成普通半字指针。</summary>
internal static class LegacyMdkGif
{
    private const string Layout = "typedef __PACKED_STRUCT { uint16_t width; uint16_t height; uint8_t flag; uint8_t bkcindex; uint8_t pixratio; } LogicalScreenDescriptor; " +
        "typedef __PACKED_STRUCT { uint16_t xoff; uint16_t yoff; uint16_t width; uint16_t height; uint8_t flag; } ImageScreenDescriptor; " +
        "typedef __PACKED_STRUCT { LogicalScreenDescriptor gifLSD; ImageScreenDescriptor gifISD; uint16_t colortbl[256]; uint16_t bkpcolortbl[256]; uint16_t numcolors; uint16_t delay; LZW_INFO *lzw; } gif89a;";
    private const string Signature = "static uint8_t gif_dispimage(FIL *filename, gif89a *gif, uint16_t x0, uint16_t y0, int Transparency, uint8_t Disposal)";
    private const string Declaration = "uint16_t *pTrans;";
    private const string Assignment = "pTrans = (uint16_t *)gif->colortbl;";
    private const string Access = "*(pTrans + OldIndex)";
    private const string Redefinition = @"(?m)^[ \t]*#[ \t]*(define|undef)\s+(gif|pTrans|colortbl|OldIndex)\b";

    internal static async Task<LegacyMdkSourceCopy?> FindAsync(string root, LegacyMdkInputs input, CancellationToken token)
    {
        if (input.Sources.Where(s => Path.GetFileName(s).Equals("gif.c", StringComparison.OrdinalIgnoreCase))
            .ToArray() is not [var source] || input.Defines.Any(d => d.Split('=')[0] is "gif" or "pTrans" or "colortbl" or "OldIndex"))

        {
            return null;
        }
        var text = await ReadAsync(source);
        if (!text.Contains(Assignment) || text.Contains("\\\n"))
        {
            return null;
        }
        var clean = LegacyMdkAbsoluteData.WithoutComments(text);
        var references = Regex.Matches(clean, @"(?m)^[ \t]*#[ \t]*include[ \t]*""(?:\./)?((?:[A-Za-z0-9_-]+/)*gif\.h)""[ \t]*$");
        if (references.Count != 1 || Regex.Count(clean, @"\bpTrans\b") != 5 || Regex.IsMatch(clean, Redefinition))
        {
            return null;
        }
        var name = references[0].Groups[1].Value;
        var directory = Path.GetDirectoryName(source)!.Replace('\\', '/');
        var header = input.IncludeDirectories.Prepend(directory).Select(dir => dir is "" or "." ? name : dir + "/" + name)
            .FirstOrDefault(file => File.Exists(PathBoundary.Resolve(root, file)));
        if (header == null || !Path.ChangeExtension(source, ".h").Equals(header, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var definition = LegacyMdkAbsoluteData.WithoutComments(await ReadAsync(header));
        if (!Regex.Replace(definition, @"\s+", " ").Contains(Layout, StringComparison.Ordinal) ||
            Regex.IsMatch(definition, Redefinition))
        {
            return null;
        }

        var start = clean.IndexOf(Signature + "\n{", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }
        var end = clean.IndexOf("\n}", start, StringComparison.Ordinal);
        if (end < 0)
        {
            return null;
        }
        var body = clean[start..end];
        if (body.IndexOfAny(['#', '"', '\'']) >= 0)
        {
            return null;
        }
        var lines = body.Split('\n').Select(line => line.Trim()).Where(line => Regex.IsMatch(line, @"\bpTrans\b"));
        if (!lines.SequenceEqual([Declaration, Assignment,
            "pic_phy.draw_hline(XPos - Cnt - 1, YPos, Cnt + 1, " + Access + ");",
            "pic_phy.draw_point(XPos - 1, YPos, " + Access + ");",
            "if (OldIndex != Transparency)ColorIndex = " + Access + ";"]))
        {
            return null;
        }

        // 两个描述符共 7 + 9 字节，但 gif89a 本身只保证字节对齐。保留原指针捕获时机，
        // 由 GCC 按 packed 成员读取，不改文件格式、结构体布局、颜色值或原有的下标检查。
        var edits = new List<Edit>
        {
            new(start + body.IndexOf(Declaration, StringComparison.Ordinal), Declaration.Length, "const gif89a *pTrans; " +
                "_Static_assert(__builtin_offsetof(gif89a, colortbl) == 16 && " +
                "__builtin_types_compatible_p(__typeof__(gif->colortbl), uint16_t[256]), \"MDK GIF palette layout mismatch\");"),
            new(start + body.IndexOf(Assignment, StringComparison.Ordinal), Assignment.Length, "pTrans = gif;")
        };
        foreach (Match read in Regex.Matches(body, Regex.Escape(Access)))

        {
            edits.Add(new(start + read.Index, read.Length, "pTrans->colortbl[OldIndex]"));
        }
        return new(source, Convert.ToHexStringLower(SHA256.HashData(Encoding.Latin1.GetBytes(text))), [.. edits]);

        async Task<string> ReadAsync(string relative)
        {
            const int limit = 128 * 1024;
            var path = PathBoundary.Resolve(root, relative);
            if (new FileInfo(path) is not { Exists: true, Length: <= limit })
            {
                return "";
            }
            var bytes = await BoundedFile.ReadAllBytesAsync(path, limit, "MDK_GIF", token);
            return bytes.AsSpan().Contains((byte)0) ? "" : Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n");
        }
    }
}
