using StudioX.Engine;
using StudioX.Foundation;

internal static class LegacyMdkAssemblyChecks
{
    internal static async Task RunAsync(string root)
    {
        const string file = "armasm-test/context.asm";
        var path = Path.Combine(root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string[] hard = ["-mcpu=cortex-m4", "-mthumb", "-mfpu=fpv4-sp-d16", "-mfloat-abi=hard"];
        const string source = """
                EXTERN current
                EXPORT save
                EXPORT dispatch
                AREA |.text|, CODE, READONLY, ALIGN=2
                THUMB
                REQUIRE8
                PRESERVE8
            save
            dispatch
                MOV32 R1, current   ; 注释中的 ]=] 及 @VAR@ 不进入生成文件
                MOV32 R2, #0
                CBZ R2, resume
                IF {FPU} != "SoftVFP"
                VSTMDB R0!, {S16-S31}
                ENDIF
                STMFD R0!, {R4-R11, R14}
                LDMFD R0!, {R4-R11, R14}
            resume
                ORR LR, R4, #0x04
                BX LR
                END
            """;
        await File.WriteAllTextAsync(path, source);
        var result = await LegacyMdkAssembly.ConvertAsync(root, file, hard, default);
        string[] expected = [".thumb_func\nsave:", ".thumb_func\ndispatch:", "movw R1, #:lower16:current",
            "movt R1, #:upper16:current", "MOVW R2,#0", "CBZ R2,resume", "VSTMDB R0!,{S16-S31}",
            "STMDB R0!,{R4-R11,R14}", "LDMIA R0!,{R4-R11,R14}", "ORR LR,R4,#0x04"];
        if (expected.Any(s => !result.Contains(s)) || result.Contains("]=]") || result.Contains('@'))

        {
            throw new InvalidOperationException("Incorrect Thumb-2 assembly migration.");
        }
        await RejectAsync(source, ["-mcpu=cortex-m4", "-mthumb", "-mfloat-abi=soft"]);
        await RejectAsync(source, ["-mcpu=cortex-m0", "-mthumb"]);
        await RejectAsync(source.Replace("EXTERN current", "EXTERN unknown"), hard);
        await RejectAsync(source.Replace("CBZ R2, resume", "CBZ R2, missing"), hard);
        await RejectAsync(source.Replace("{R4-R11, R14}", "{R0-R7, LR}"), hard);
        await RejectAsync(source.Replace("{R4-R11, R14}", "{R1-R11, R8}"), hard);
        await RejectAsync(source.Replace("ENDIF", ""), hard);
        await RejectAsync(source.Replace("BX LR", "INCBIN private.bin"), hard);
        await RejectAsync(source.Replace("BX LR", "BX LR ]=] @VAR@"), hard);
        await RejectAsync(source + "\n    MOV R1,R2", hard);
        Console.WriteLine("PASS MDK Thumb-2 context assembly, FPU and directive guards.");

        async Task RejectAsync(string text, string[] flags)
        {
            await File.WriteAllTextAsync(path, text);
            try
            {
                await LegacyMdkAssembly.ConvertAsync(root, file, flags, default);
            }
            catch (StudioXException e) when (e.Code == "MDK_ASM")
            {
                return;
            }
            throw new InvalidOperationException("Unsafe or incompatible ARMASM input accepted.");
        }
    }
}
