using System.Text;
using StudioX.Engine;

internal static class LegacyMdkTouchChecks
{
    internal static async Task RunAsync(string root, LegacyMdkInputs input)
    {
        const string source = "屏幕 驱动/BSP/TOUCH/touch.c";
        const string header = """
            #ifndef __TOUCH_H__
            #define __TOUCH_H__
            #define TP_PRES_DOWN 0x8000
            #define TP_CATH_PRES 0x4000
            #define CT_MAX_TOUCH 10
            typedef struct {
                uint8_t (*init)(void);
                uint8_t (*scan)(uint8_t);
                void (*adjust)(void);
                uint16_t x[CT_MAX_TOUCH];
                uint16_t y[CT_MAX_TOUCH];
                uint16_t sta;
            } _m_tp_dev;
            extern _m_tp_dev tp_dev;
            static uint8_t tp_scan(uint8_t mode);
            #endif
            """;
        const string unit = """
            /* 状态高位，保留字节 ]=] ${UNTRUSTED} */
            #include "./BSP/TOUCH/touch.h"
            _m_tp_dev tp_dev = { tp_init, tp_scan, tp_adjust, 0 };
            static uint8_t tp_scan(uint8_t mode)
            {
                if (T_PEN == 0) { tp_dev.sta = TP_PRES_DOWN | TP_CATH_PRES; }
                else { tp_dev.sta &= ~TP_PRES_DOWN; }
                return tp_dev.sta /* 当前状态 */ & TP_PRES_DOWN;
            }
            """;
        var dir = Directory.CreateDirectory(Path.Combine(root, "touch-checks")).FullName;
        var target = input with
        {
            Sources = [source],
            IncludeDirectories = ["屏幕 驱动"],
            Defines = []
        };
        var path = Path.Combine(dir, source);
        var declaration = Path.ChangeExtension(path, ".h");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        var transform = await Find(unit, header) ?? throw new InvalidOperationException("Missing 16-bit touch status fix.");
        var corrected = unit.Replace("return tp_dev.sta", "return (tp_dev.sta").Replace("& TP_PRES_DOWN;", "& TP_PRES_DOWN) != 0;");
        var bytes = encoding.GetBytes(unit.ReplaceLineEndings("\n"));
        var copy = Encoding.Latin1.GetString(bytes);
        foreach (var edit in transform.Edits.Reverse())

        {
            copy = copy.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Text);
        }
        var inputs = "\"${SX_ROOT}/" + source + "\"";
        var script = transform.Render(ref inputs, "mdk-touch.c");
        if (!Encoding.Latin1.GetBytes(copy).SequenceEqual(encoding.GetBytes(corrected.ReplaceLineEndings("\n"))) ||
            !(await File.ReadAllBytesAsync(path)).SequenceEqual(encoding.GetBytes(unit.ReplaceLineEndings("\r\n"))) ||
            !(await File.ReadAllBytesAsync(declaration)).SequenceEqual(encoding.GetBytes(header.ReplaceLineEndings("\r\n"))) ||
            !inputs.Contains("mdk-touch.c") || !script.Contains(transform.Hash) || script.Contains("UNTRUSTED") || script.Contains("-Wno"))

        {
            throw new InvalidOperationException("Touch ABI, source bytes or private copy changed unexpectedly.");
        }

        foreach (var other in new[]
        {
            header.Replace("0x8000", "0x80"), header.Replace("uint16_t sta", "uint8_t sta"),
            header.Replace("uint8_t (*scan)", "uint16_t (*scan)"), header.Replace("static uint8_t", "static uint16_t"),
            header.Replace("(*scan)(uint8_t)", "(*scan)(uint16_t)"), header.Replace("#define TP_PRES_DOWN", "// #define TP_PRES_DOWN")
        })

        {
            if (await Find(unit, other) != null)
            {
                throw new InvalidOperationException("Unknown touch status ABI converted.");
            }
        }
        foreach (var other in new[]
        {
            corrected, unit.Replace("tp_init, tp_scan", "tp_init, other_scan"), unit.Replace("static uint8_t", "uint16_t"),
            unit.Replace("~TP_PRES_DOWN", "~TP_CATH_PRES"), unit.Replace("return tp_dev", "if (mode) return 2;\n    return tp_dev"),
            unit + "\nint read(void) { return tp_scan(0); }", "#if 0\n" + unit + "\n#endif"
        })

        {
            if (await Find(other, header) != null)
            {
                throw new InvalidOperationException("Unknown touch scan semantics converted.");
            }
        }
        if (await Find(unit, header, target with
        {
            Defines = ["TP_PRES_DOWN=1"]
        }) != null)

        {
            throw new InvalidOperationException("Touch mask override ignored.");
        }
        Directory.CreateDirectory(Path.Combine(dir, "other/BSP/TOUCH"));
        await File.WriteAllTextAsync(Path.Combine(dir, "other/BSP/TOUCH/touch.h"), header);
        if (await Find(unit, header, target with
        {
            IncludeDirectories = ["other", "屏幕 驱动"]
        }) != null)

        {
            throw new InvalidOperationException("Touch header lookup order ignored.");
        }
        Console.WriteLine("PASS touch bit 15 to Boolean result, callback ABI, original GBK bytes and header selection.");

        async Task<LegacyMdkSourceCopy?> Find(string text, string declarations, LegacyMdkInputs? variant = null)
        {
            await File.WriteAllBytesAsync(path, encoding.GetBytes(text.ReplaceLineEndings("\r\n")));
            await File.WriteAllBytesAsync(declaration, encoding.GetBytes(declarations.ReplaceLineEndings("\r\n")));
            return await LegacyMdkTouch.FindAsync(dir, variant ?? target, default);
        }
    }
}
