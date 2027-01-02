using System.Xml.Linq;
using StudioX.Engine;
using StudioX.Foundation;

internal static class LegacyMdkCompatibilityChecks
{
    public static async Task RunAsync(string root, LegacyMdkTarget target)
    {
        if (LegacyMdkReader.Stm32SplSymbol("STM32F103C8T6") != "STM32F10X_MD" ||
            LegacyMdkReader.Stm32SplSymbol("STM32F103C8Tx") != "STM32F10X_MD" ||
            LegacyMdkReader.Stm32SplSymbol("STM32F407ZG") != null)

        {
            throw new InvalidOperationException("Incorrect SPL density.");
        }

        var input = await LegacyMdkReader.ReadAsync(root, target, default);
        await LegacyMdkAbsoluteDataChecks.RunAsync(root, input);
        await LegacyMdkRetargetChecks.RunAsync(root, input);
        await LegacyMdkMiddlewareChecks.RunAsync(root, input);
        await LegacyMdkGifChecks.RunAsync(root, input);
        await LegacyMdkTouchChecks.RunAsync(root, input);
        var copy = Directory.CreateDirectory(Path.Combine(root, "variants")).FullName;
        var original = await File.ReadAllTextAsync(Path.Combine(root, input.Startup));
        var startup = Path.Combine(copy, "startup_test.s");
        var m3 = input with
        {
            Startup = Path.GetFileName(startup)
        };
        var m4 = m3 with
        {
            CpuFlags = ["-mcpu=cortex-m4", "-mthumb", "-mfpu=fpv4-sp-d16", "-mfloat-abi=hard"]
        };
        var fpu = original.Replace("Reset_Handler PROC", """
            Reset_Handler PROC
            LDR R0, =0xE000ED88
            LDR R1,[R0]
            ORR R1,R1,#(0xF << 20)
            STR R1,[R0]
            """);
        await File.WriteAllTextAsync(startup, fpu);
        var result = await LegacyMdkRuntime.CreateAsync(copy, target.Name, m4, default);
        if (!result.Startup.Contains("0xE000ED88") || !result.Startup.Contains("bl SystemInit"))

        {
            throw new InvalidOperationException("Missing FPU setup or SystemInit.");
        }
        await CheckMemoryAsync(copy, target.Name, m4);
        await RejectAsync("MDK_STARTUP", () => LegacyMdkRuntime.CreateAsync(copy, target.Name, m3, default));
        await File.WriteAllTextAsync(startup, fpu.Replace("0xE000ED88", "0xE000ED80"));
        await RejectAsync("MDK_STARTUP", () => LegacyMdkRuntime.CreateAsync(copy, target.Name, m4, default));

        const string cpu = """IRAM(0x20000000,0x5000) IROM(0x08000000,0x10000) CPUTYPE("Cortex-M3")""";
        var linker = XElement.Parse("""
            <LDads><umfTarg>0</umfTarg><useFile>0</useFile>
            <TextAddressRange>0x08000000</TextAddressRange><DataAddressRange>0x20000000</DataAddressRange></LDads>
            """);
        _ = LegacyMdkCpu.Read(cpu, null, linker);
        linker.SetElementValue("TextAddressRange", "0x08002000");
        await RejectAsync("MDK_MEMORY", () => Task.FromResult(LegacyMdkCpu.Read(cpu, null, linker)));
        Console.WriteLine("PASS SPL part suffix, MDK explicit bases and FPU reset checks.");
    }

    private static async Task CheckMemoryAsync(string root, string target, LegacyMdkInputs m4)
    {
        const string split = """IRAM(0x20000000-0x2001BFFF) IRAM2(0x2001C000-0x2001FFFF) IROM(0x8000000-0x80FFFFF) FPU2 CPUTYPE("Cortex-M4")""";
        var ads = XElement.Parse("<ArmAdsMisc><Im2Chk>1</Im2Chk><RvdsVP>1</RvdsVP></ArmAdsMisc>");
        var cpu = LegacyMdkCpu.Read(split, ads);
        if (cpu.Ram != new LegacyMdkCpu.Region(0x20000000, 0x1c000) ||
            cpu.ExtraRam != new LegacyMdkCpu.Region(0x2001c000, 0x4000) ||
            !cpu.Flags.SequenceEqual(["-mcpu=cortex-m4", "-mthumb", "-mfpu=fpv4-sp-d16", "-mfloat-abi=soft"]))

        {
            throw new InvalidOperationException("SRAM1/2 or software floating point settings changed.");
        }
        var rt = await LegacyMdkRuntime.CreateAsync(root, target, m4 with
        {
            CpuFlags = cpu.Flags,
            RamOrigin = cpu.Ram.Origin,
            RamBytes = cpu.Ram.Bytes,
            ExtraRamOrigin = cpu.ExtraRam.Origin,
            ExtraRamBytes = cpu.ExtraRam.Bytes
        }, default);
        if (!rt.Startup.Contains("0xE000ED88") || !rt.Linker.Contains("ORIGIN = 0x20000000, LENGTH = 0x1C000"))

        {
            throw new InvalidOperationException("Lost CPACR setup or merged SRAM banks.");
        }
        await RejectAsync("MDK_MEMORY", () => Task.FromResult(LegacyMdkCpu.Read(split.Replace("FPU2", ""), ads)));
        await RejectAsync("MDK_MEMORY", () => Task.FromResult(LegacyMdkCpu.Read(split.Replace("1C000", "1B000"), ads)));

        const string sram = """IRAM(0x20000000,0x20000) IRAM2(0x10000000,0x10000) IROM(0x8000000,0x100000) FPU2 CPUTYPE("Cortex-M4")""";
        var table = XElement.Parse("""
            <OnChipMemories>
              <IRAM><StartAddress>0x20000000</StartAddress><Size>0x20000</Size></IRAM>
              <OCR_RVCT4><StartAddress>0x20001000</StartAddress><Size>0x19000</Size></OCR_RVCT4>
              <OCR_RVCT9><StartAddress>0x2001a000</StartAddress><Size>0x6000</Size></OCR_RVCT9>
            </OnChipMemories>
            """);
        ads.Add(table);
        var image = LegacyMdkCpu.Read(sram, ads, allowSramImage: true);
        if (image.Flash != new LegacyMdkCpu.Region(0x20001000, 0x19000) ||
            image.Ram != new LegacyMdkCpu.Region(0x2001a000, 0x6000) || image.ExtraRam.Origin != 0x10000000)

        {
            throw new InvalidOperationException("SRAM IAP windows changed.");
        }
        await CheckSramLoadAsync(Path.Combine(root, "SRAM"), sram, ads);
        await RejectAsync("MDK_MEMORY", () => Task.FromResult(LegacyMdkCpu.Read(sram, ads)));
        Task RejectImage() => RejectAsync("MDK_MEMORY", () => Task.FromResult(LegacyMdkCpu.Read(sram, ads, allowSramImage: true)));
        table.Element("OCR_RVCT4")!.SetElementValue("Size", "0x19001");
        await RejectImage();
        table.Element("OCR_RVCT4")!.SetElementValue("Size", "0x19000");
        ads.SetElementValue("NoZi4", "1");
        await RejectImage();
        ads.SetElementValue("NoZi4", "0");
        table.Element("IRAM")!.Remove();
        await RejectImage();
        Console.WriteLine("PASS split SRAM, software FP, SRAM IAP limits and no-init guard.");
    }

    private static async Task CheckSramLoadAsync(string root, string cpu, XElement ads)
    {
        var (xml, startup) = LegacyMdkChecks.Sample();
        var target = new LegacyMdkTarget("Keil/demo.uvprojx", "控制器", "STM32F407ZGTx");
        var projectXml = XDocument.Parse(xml);
        projectXml.Descendants("Device").Single().Value = target.Device;
        projectXml.Descendants("Cpu").Single().Value = cpu;
        projectXml.Descendants("ArmAdsMisc").Single().ReplaceWith(new XElement(ads));
        Directory.CreateDirectory(Path.Combine(root, "Keil"));
        var path = Path.Combine(root, target.File);
        await File.WriteAllTextAsync(path, projectXml.ToString());
        await File.WriteAllTextAsync(Path.Combine(root, "Keil/startup_demo.s"), startup);
        await File.WriteAllTextAsync(Path.Combine(root, "main.cpp"), "int main() { while (1) {} }");
        var preview = await LegacyMdkService.PreviewAsync(root, target);
        var old = preview with
        {
            Vendor = preview.Vendor! with
            {
                CMakeTarget = null
            }
        };
        await CheckAsync(old);
        var converted = await VendorProjectService.ImportAsync(root, preview);
        File.Move(path, path + ".bak");
        await CheckAsync(converted);
        var script = await File.ReadAllTextAsync(Path.Combine(root, "CMakeLists.txt"));
        if (!script.Contains("SRAM_LOAD (rx) : ORIGIN = 0x20001000, LENGTH = 0x19000") ||
            !script.Contains("> RAM AT > SRAM_LOAD") || script.Contains("> FLASH") ||
            !OpenOcdService.UnavailableMessage(converted).Contains("SRAM") ||
            VendorProjectService.IsSramLoad(target.Device, 0x08000000, 0x19000) ||
            VendorProjectService.IsSramLoad(target.Device, 0x20001000, 0x20000))

        {
            throw new InvalidOperationException("Incorrect SRAM load address, limit or hardware restriction.");
        }

        async Task CheckAsync(ProjectManifest project)
        {
            var status = await VendorProjectService.CheckAsync(root, project, default);
            if (!status.Contains("SRAM 装载 0x20001000 + 0x19000") || !status.Contains("RAM 数据 0x2001A000 + 0x6000") ||
                !status.Contains("仅构建") || project.Vendor?.MdkBuildOnly != true ||
                ProjectCapabilities.For(project) is not { Download: false, Debug: false })

            {
                throw new InvalidOperationException("SRAM image advertised as a Flash target: " + status);
            }
        }
    }

    private static async Task RejectAsync(string code, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (StudioXException ex) when (ex.Code == code)
        {
            return;
        }
        throw new InvalidOperationException("Expected " + code);
    }
}
