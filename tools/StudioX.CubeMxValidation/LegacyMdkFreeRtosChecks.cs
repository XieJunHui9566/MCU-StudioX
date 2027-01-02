using StudioX.Engine;

internal static class LegacyMdkFreeRtosChecks
{
    internal static async Task RunAsync(string root)
    {
        const string config = """
            #define xPortPendSVHandler PendSV_Handler
            #define vPortSVCHandler SVC_Handler
            """;
        if (!LegacyMdkFreeRtos.CompatibleSettings(config) ||
            !LegacyMdkFreeRtos.CompatibleSettings(config + "\n#define xPortSysTickHandler SysTick_Handler /* direct */") ||
            LegacyMdkFreeRtos.CompatibleSettings(config + "\n#undef vPortSVCHandler") ||
            LegacyMdkFreeRtos.CompatibleSettings(config + "\n#define xPortSysTickHandler OtherTick") ||
            LegacyMdkFreeRtos.CompatibleSettings("/*\n" + config + "\n*/") ||
            LegacyMdkFreeRtos.CompatibleSettings(config.Replace("PendSV_Handler", "CustomHandler")))

        {
            throw new InvalidOperationException("FreeRTOS vector guard failed.");
        }

        var path = Directory.CreateDirectory(Path.Combine(root, "freertos-test")).FullName;
        const string port = "portable/RVDS/ARM_CM4F";
        Directory.CreateDirectory(Path.Combine(path, port));
        var file = port + "/port.c";
        await File.WriteAllTextAsync(Path.Combine(path, file), "/* FreeRTOS Kernel V10.4.6 */\nvoid modified(void) {}");
        var input = new LegacyMdkInputs("main.c", "startup.s", [file, "tasks.c", "list.c", "queue.c"],
            [port, "include"], [], ["-mcpu=cortex-m4", "-mthumb", "-mfloat-abi=hard", "-mfpu=fpv4-sp-d16"],
            0x8000000, 0x100000, 0x20000000, 0x20000);
        var vectors = new string[16];
        vectors[11] = "SVC_Handler";
        vectors[14] = "PendSV_Handler";
        vectors[15] = "SysTick_Handler";
        if (await LegacyMdkFreeRtos.FindAsync(path, input, default, vectors) != null)

        {
            throw new InvalidOperationException("FreeRTOS replacement ignored a modified RVDS port.");
        }
        Console.WriteLine("PASS FreeRTOS interrupt mappings and altered RVDS source guard.");
    }
}
