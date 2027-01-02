using StudioX.Engine;
using StudioX.Foundation;

internal static class VendorGdF527Checks
{
    public static async Task RunAsync()
    {
        using var workspace = new ToolWorkspace();
        var root = workspace.DirectoryPath;
        const string file = "firmware.ld";
        var path = Path.Combine(root, file);
        File.WriteAllText(Path.Combine(root, "main.c"), "");
        foreach (var (ids, flash, main) in new[]
        {
            ("GD32F527IMK7 GD32F527IMT7 GD32F527RMT7 GD32F527VMT7 GD32F527ZMT7", 4096u, 1024u),
            ("GD32F527ISK7 GD32F527IST7 GD32F527RST7 GD32F527VST7 GD32F527ZST7", 7680u, 512u)
        })
        {
            string[] flags = ["-mcpu=cortex-m33", "-mthumb", "-mfloat-abi=hard", "-mfpu=fpv4-sp-d16"];
            foreach (var id in ids.Split(' '))
            {
                var profile = VendorGdHardware.Find(id);
                if (profile?.Target.Tcm?.MainKiB != main || profile.Target.FlashKiB != flash || !profile.MatchesCpu(flags))

                {
                    throw new InvalidOperationException("Incorrect main RAM, Flash or FPU for " + id);
                }
            }
            var layout = VendorGdTarget.Find(ids.Split(' ')[0])!.Tcm!;
            const string tcm = "TCMRAM (xrw) : ORIGIN = 0x10000000, LENGTH = 64K";
            string Script(string size) => $$"""
                /* 保留注释和同值的其它常量 LENGTH = {{main + 64}}K */
                MEMORY {
                  FLASH (rx) : ORIGIN = 0x08000000, LENGTH = {{flash}}K
                  RAM (xrw) : ORIGIN = 0x20000000, LENGTH = {{size}}
                  {{tcm}}
                }
                SECTIONS { .tcmram : { *(.tcmram) } > TCMRAM AT> FLASH }
                """;
            var old = Script((main + 64) + "K");
            var current = Script(main + "K");
            File.WriteAllText(path, old);
            var memory = VendorBuildInputs.ReadMemory(root, file, layout, out var copy);
            if (memory.RamBytes != main * 1024 || copy != current)
            {
                throw new InvalidOperationException("Wrong TCM adjustment");
            }
            var plan = new VendorBuildPlan("main.c", file, ["main.c"], [], [], flags, 0x08000000, flash * 1024,
                0x20000000, main * 1024)
            {
                TcmLayout = layout,
                PrivateLinkerScript = copy
            };
            VendorBuildInputs.Validate(root, plan);
            var directory = await VendorCMake.PrepareAsync(Path.Combine(root, ".build"), plan, new(), default);
            if (File.ReadAllText(path) != old || File.ReadAllText(Path.Combine(directory, "memory.ld")) != current ||
                !File.ReadAllText(Path.Combine(directory, "CMakeLists.txt")).Contains("-T${CMAKE_CURRENT_SOURCE_DIR}/memory.ld"))

            {
                throw new InvalidOperationException("F527 must link against a private, bounded copy.");
            }
            File.WriteAllText(path, current);
            VendorBuildInputs.ReadMemory(root, file, layout, out copy);
            if (copy != null)
            {
                throw new InvalidOperationException("Already correct RAM was edited.");
            }
            File.WriteAllText(path, Script("0x" + ((main + 64) * 1024).ToString("x")));
            VendorBuildInputs.ReadMemory(root, file, layout, out copy);
            if (copy != Script((main * 1024).ToString()))
            {
                throw new InvalidOperationException("Byte length was not normalized.");
            }
            foreach (var bad in new[] { old.Replace(tcm, ""), old.Replace("0x10000000", "0x20000000"),
                         current.Replace("64K", "65K"), Script((main - 64) + "K"), current.Replace(tcm, tcm + "\n" + tcm),
                         current.Replace(tcm, tcm + "\nEXTRA : ORIGIN = 0x20100000, LENGTH = 8K") })
            {
                File.WriteAllText(path, bad);
                try
                {
                    VendorBuildInputs.ReadMemory(root, file, layout, out _);
                }
                catch (StudioXException ex) when (ex.Code == "VENDOR_MEMORY")
                {
                    continue;
                }
                throw new InvalidOperationException("Ambiguous memory layout was accepted: " + bad);
            }
        }
        Console.WriteLine("PASS F527 ten parts, 512/1024 KiB main RAM, separate 64 KiB TCM and private linker handling.");
        foreach (var (id, main, tcm) in new[] { ("GD32G533RCT7", 44u, 20u), ("GD32G553QET7", 96u, 32u) })
        {
            var target = VendorGdTarget.Find(id)!;
            string Layout(uint ram, bool split) =>
                $"MEMORY {{\nFLASH (rx) : ORIGIN = 0x08000000, LENGTH = {target.FlashKiB}K\nRAM (xrw) : ORIGIN = 0x20000000, LENGTH = {ram}K\n" +
                (split ? $"TCMSRAM (xrw) : ORIGIN = 0x10000000, LENGTH = {tcm}K\n" : "") + "}";
            foreach (var (ram, split) in new[] { (main, true), (main + tcm, true), (main + tcm, false) })
            {
                File.WriteAllText(path, Layout(ram, split));
                var memory = VendorBuildInputs.ReadMemory(root, file, target.Tcm, out var copy);
                if (memory.RamBytes != (split ? main : main + tcm) * 1024 || !target.MatchesRam(memory.RamBytes) ||
                    copy != (split && ram != main ? Layout(main, true) : null))

                {
                    throw new InvalidOperationException("Incorrect TCM alias handling for " + id);
                }
            }
        }
        Console.WriteLine("PASS G533/G553 alias, split and double-counted linker layouts.");
    }
}
