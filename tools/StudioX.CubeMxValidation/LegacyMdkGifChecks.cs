using System.Text;
using StudioX.Engine;

internal static class LegacyMdkGifChecks
{
    internal static async Task RunAsync(string root, LegacyMdkInputs input)
    {
        const string source = "图像 测试/PICTURE/gif.c";
        const string header = """
            typedef __PACKED_STRUCT { uint16_t width; uint16_t height; uint8_t flag; uint8_t bkcindex; uint8_t pixratio; } LogicalScreenDescriptor;
            typedef __PACKED_STRUCT { uint16_t xoff; uint16_t yoff; uint16_t width; uint16_t height; uint8_t flag; } ImageScreenDescriptor;
            typedef __PACKED_STRUCT {
                LogicalScreenDescriptor gifLSD; ImageScreenDescriptor gifISD;
                uint16_t colortbl[256]; uint16_t bkpcolortbl[256];
                uint16_t numcolors; uint16_t delay; LZW_INFO *lzw;
            } gif89a;
            """;
        const string body = """
            #include "./PICTURE/gif.h"
            /* 彩色调色板 ]=] @UNTRUSTED@ */
            static uint8_t gif_dispimage(FIL *filename, gif89a *gif, uint16_t x0, uint16_t y0, int Transparency, uint8_t Disposal)
            {
                uint16_t *pTrans;
                int XPos = 0, YPos = 0, Cnt = 0, OldIndex = 1, ColorIndex = 0;
                pTrans = (uint16_t *)gif->colortbl;
                pic_phy.draw_hline(XPos - Cnt - 1, YPos, Cnt + 1, *(pTrans + OldIndex));
                pic_phy.draw_point(XPos - 1, YPos, *(pTrans + OldIndex));
                if (OldIndex != Transparency)ColorIndex = *(pTrans + OldIndex);
                return 0;
            }
            """;
        var path = Path.Combine(root, source);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var target = input with
        {
            Sources = [source],
            IncludeDirectories = ["图像 测试"]
        };
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        var conversion = await Find(body, header) ?? throw new InvalidOperationException("Packed GIF palette missed.");
        var inputs = "\"${SX_ROOT}/" + source + "\"";
        var script = conversion.Render(ref inputs, "mdk-gif.c");
        var content = Encoding.Latin1.GetString(encoding.GetBytes(body.ReplaceLineEndings("\n")));
        foreach (var edit in conversion.Edits.Reverse())

        {
            content = content.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Text);
        }
        var original = await File.ReadAllBytesAsync(path);
        if (conversion.Edits.Length != 5 || !content.Contains("const gif89a *pTrans;") || !content.Contains("pTrans = gif;") ||
            content.Contains("*(pTrans") || content.Split("pTrans->colortbl[OldIndex]").Length != 4 ||
            !content.Contains("__builtin_offsetof(gif89a, colortbl) == 16") || !inputs.Contains("mdk-gif.c") ||
            !script.Contains(conversion.Hash) || !script.Contains("#line") || script.Contains("UNTRUSTED") || script.Contains("-Wno") ||
            !encoding.GetBytes(body.ReplaceLineEndings("\r\n")).SequenceEqual(original))

        {
            throw new InvalidOperationException("Incorrect GIF palette access or modification outside the private source copy.");
        }
        Console.WriteLine("PASS GIF palette layout, direct packed reads and original source bytes.");

        foreach (var mismatch in new[] { body.Replace("uint16_t *pTrans;", "uint32_t *pTrans;"),
            body.Replace("pTrans + OldIndex", "pTrans + Index"), body.Replace("return 0;", "pTrans++; return 0;"),
            body.Replace("ColorIndex = *", "ColorIndex = &*"), "#define colortbl other\n" + body, "/*\n" + body + "\n*/" })

        {
            if (await Find(mismatch, header) != null)
            {
                throw new InvalidOperationException("Unverified GIF pointer transformed.");
            }
        }
        if (await Find(body, header.Replace("colortbl[256]", "colortbl[512]")) != null ||
            await Find(body, header.Replace("__PACKED_STRUCT", "struct")) != null)

        {
            throw new InvalidOperationException("Modified GIF palette layout accepted.");
        }
        Directory.CreateDirectory(Path.Combine(root, "shadow/PICTURE"));
        await File.WriteAllTextAsync(Path.Combine(root, "shadow/PICTURE/gif.h"), header);
        target = target with
        {
            IncludeDirectories = ["shadow", "图像 测试"]
        };
        if (await Find(body, header) != null)
        {
            throw new InvalidOperationException("Shadowed GIF header accepted.");
        }

        async Task<LegacyMdkSourceCopy?> Find(string text, string layout)
        {
            await File.WriteAllBytesAsync(path, encoding.GetBytes(text.ReplaceLineEndings("\r\n")));
            await File.WriteAllTextAsync(Path.ChangeExtension(path, ".h"), layout);
            return await LegacyMdkGif.FindAsync(root, target, default);
        }
    }
}
