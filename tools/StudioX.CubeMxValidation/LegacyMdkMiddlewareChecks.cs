using StudioX.Engine;

internal static class LegacyMdkMiddlewareChecks
{
    internal static async Task RunAsync(string root, LegacyMdkInputs input)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "middlewares")).FullName;
        Directory.CreateDirectory(Path.Combine(dir, "fat"));
        const string fatHeader = """
            #define FF_DEFINED 86606
            typedef unsigned int UINT;
            FRESULT f_read (FIL* fp, void* buff, UINT btr, UINT* br);
            FRESULT f_write (FIL* fp, const void* buff, UINT btw, UINT* bw);
            """;
        var header = Path.Combine(dir, "fat", "ff.h");
        await File.WriteAllTextAsync(header, fatHeader);
        var target = input with
        {
            Sources = ["fat/ff.c"],
            IncludeDirectories = [".", "fat"]
        };
        var fat = await LegacyMdkFatFs.FindAsync(dir, target, default) ?? throw new InvalidOperationException("Missing FatFs bridge.");
        var includes = "";
        var script = fat.Render(ref includes);
        if (fat.Headers.Length != 2 || !script.Contains("SX_MDK_FATFS_IMPL=1") || !script.Contains("#include_next <fat/ff.h>") ||
            !script.Contains("default: f_read") || !script.Contains("default: f_write") || !includes.Contains("mdk-fatfs"))

        {
            throw new InvalidOperationException("FatFs implementation or native UINT path not preserved.");
        }
        await File.WriteAllTextAsync(Path.Combine(dir, "ff.h"), "/* another library */");
        if ((await LegacyMdkFatFs.FindAsync(dir, target, default))?.Headers is not ["fat/ff.h"])

        {
            throw new InvalidOperationException("Unrelated ff.h was shadowed.");
        }
        await File.WriteAllTextAsync(header, fatHeader.Replace("UINT* br", "uint16_t* br"));
        if (await LegacyMdkFatFs.FindAsync(dir, target, default) != null)

        {
            throw new InvalidOperationException("Unknown FatFs ABI was converted.");
        }

        Directory.CreateDirectory(Path.Combine(dir, "lvgl/src/core"));
        const string settings = """
            #define LV_TICK_CUSTOM 1
            #define LV_TICK_CUSTOM_INCLUDE "FreeRTOS.h"
            #define LV_TICK_CUSTOM_SYS_TIME_EXPR (xTaskGetTickCount())
            """;
        var conf = Path.Combine(dir, "lvgl/lv_conf.h");
        await File.WriteAllTextAsync(conf, settings);
        await File.WriteAllTextAsync(Path.Combine(dir, "lvgl/src/core/lv_obj_tree.h"),
            "struct _lv_obj_t * lv_obj_get_child(const struct _lv_obj_t * obj, int32_t id);");
        var path = Path.Combine(dir, "lv_panel.c");
        const string application = """
            static void log(const char *p) { }
            void panel(void) {
                log("pow(1,2)");
                lv_obj_t * child = lv_obj_get_child(obj, NULL);
                printf("%p", NULL);
            }
            """;
        await File.WriteAllTextAsync(path, application, System.Text.Encoding.UTF8);
        target = input with
        {
            Sources = ["lvgl/src/hal/lv_hal_tick.c", "lv_panel.c"],
            Defines = []
        };
        var lv = await LegacyMdkLvgl.FindAsync(dir, target, default);
        if (lv is not { Copies: [var copy] } || !lv.Headers.Contains("-includetask.h") || lv.Headers.Contains("math.h") ||
            copy.Edits is not [{ Text: "0", Length: 4 } edit] ||
            edit.Start != 3 + application.ReplaceLineEndings("\n").IndexOf("NULL", StringComparison.Ordinal))

        {
            throw new InvalidOperationException("LVGL tick, NULL index or UTF-8 BOM offset not preserved.");
        }
        await File.WriteAllTextAsync(conf, settings.Replace("CUSTOM 1", "CUSTOM 0"));
        if (await LegacyMdkLvgl.FindAsync(dir, target with
        {
            Defines = ["NULL=0"]
        }, default) != null)

        {
            throw new InvalidOperationException("Custom NULL or disabled tick was overridden.");
        }
        Console.WriteLine("PASS MDK middleware header precedence, FatFs ABI, LVGL tick and isolated index conversions.");
    }
}
