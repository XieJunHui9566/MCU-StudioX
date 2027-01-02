using System.Text.Json;
using System.Xml.Linq;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;

internal static class LegacyMdkChecks
{
    // 与 ProjectSourceSnapshot.HashAsync(root, false, ...) 同序。只允许导入新增根入口，
    // 原厂 MDK 描述、Scatter、旧汇编和子目录 CMakeLists.txt 全部参与比对。
    internal static string OriginalInputs(string root, CancellationToken token = default) =>
        SourceFingerprint.Compute(ProjectSourceSnapshot.Files(root, token: token)
            .Where(path => path != "CMakeLists.txt").Order(StringComparer.Ordinal)
            .Select(path => (path, PathBoundary.Resolve(root, path))), token);

    internal static (string Project, string Startup) Sample()
    {
        var xml = """
            <?xml version="1.0" encoding="GBK"?>
            <Project><Targets><Target><TargetName>控制器</TargetName><TargetOption><TargetCommonOption>
              <Device>STM32F103C8</Device>
              <Cpu>IRAM(0x20000000-0x20004FFF) IROM(0x08000000-0x0800FFFF) CPUTYPE("Cortex-M3")</Cpu>
            </TargetCommonOption><TargetArmAds><ArmAdsMisc><OnChipMemories>
              <OCR_RVCT4><StartAddress>0x08002000</StartAddress><Size>0xE000</Size></OCR_RVCT4>
            </OnChipMemories></ArmAdsMisc><LDads/></TargetArmAds></TargetOption>
            <Groups><Group><Files>
              <File><FileType>8</FileType><FilePath>..\main.cpp</FilePath></File>
              <File><FileType>2</FileType><FilePath>startup_demo.s</FilePath></File>
              <File><FilePath>excluded.c</FilePath><FileOption><CommonProperty>
                <IncludeInBuild>0</IncludeInBuild>
              </CommonProperty></FileOption></File>
            </Files></Group></Groups></Target></Targets></Project>
            """;
        var startup = """
            Stack_Size EQU 0x400
            Heap_Size EQU 0
            __Vectors DCD __initial_sp
            DCD Reset_Handler
            DCD NMI_Handler
            DCD HardFault_Handler
            """ + "\n" + string.Concat(Enumerable.Repeat("DCD 0\n", 12)) + """
            __Vectors_End
            Reset_Handler PROC
            LDR R0, =SystemInit
            BLX R0
            LDR R0, =__main
            BX R0
            ENDP
            EXPORT NMI_Handler [WEAK]
            EXPORT HardFault_Handler [WEAK]
            NMI_Handler
            HardFault_Handler
            B .
            END
            """;
        return (xml, startup);
    }

    // 使用独立的小工程覆盖旧格式、中文编码和拒绝分支，无需本机 Keil、器件包或厂商例程。
    internal static async Task CheckDiscoveryAsync(string root, ProjectDirectoryInspector inspector)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "Keil")).FullName;
        var file = Path.Combine(dir, "demo.uvproj");
        var asm = Path.Combine(dir, "startup_demo.s");
        var (xml, startup) = Sample();
        Task Write(string text) => File.WriteAllTextAsync(file, text,
            System.Text.CodePagesEncodingProvider.Instance.GetEncoding(936)!);
        const string otherTargets = """
            <Target><TargetName>Keil C51</TargetName><ToolsetName>MCS-51</ToolsetName><TargetOption>
              <TargetCommonOption><Device>AT89C51</Device></TargetCommonOption><Target51/>
            </TargetOption></Target>
            <Target><TargetName>Keil C251</TargetName><ToolsetName>MCS-251</ToolsetName><TargetOption>
              <TargetCommonOption><Device>80C251</Device></TargetCommonOption><Target251/>
            </TargetOption></Target>
            """;
        await Write("<Project><Targets>" + otherTargets + "</Targets></Project>");
        await RejectAsync("PROJECT_UNKNOWN", () => inspector.InspectAsync(root));
        Check(!File.Exists(Path.Combine(root, "CMakeLists.txt")) && !Directory.Exists(Path.Combine(root, ".studiox")),
            "Non-ARM discovery modified a Keil project.");
        await Write(xml.Replace("</Targets>", otherTargets + "</Targets>"));
        await File.WriteAllTextAsync(asm, startup);
        await File.WriteAllTextAsync(Path.Combine(root, "main.cpp"), "int main() { while (1) {} }");
        var result = await inspector.InspectAsync(root);
        if (result.Mdk is not [{ Name: "控制器" } target])
        {
            throw new InvalidOperationException("Expected only the ARM target in a mixed GBK project.");
        }
        await Write(xml);
        Task<ProjectManifest> Preview() => LegacyMdkService.PreviewAsync(root, target);
        var preview = await Preview();
        var memory = preview.Vendor!.CMakeTarget ?? throw new InvalidOperationException("Missing ARM CMake target.");
        Check(preview.EntryFile == "main.cpp" && memory.FlashOrigin == 0x08002000 && memory.FlashBytes == 0xE000,
            "MDK offset or entry file lost.");
        Check(!ProjectCapabilities.For(preview).Download, "A bootloader partition enabled full-chip hardware access.");
        await LegacyMdkCompatibilityChecks.RunAsync(root, target);
        await LegacyMdkAssemblyChecks.RunAsync(root);
        await LegacyMdkLibraryChecks.RunAsync(root);
        await LegacyMdkFreeRtosChecks.RunAsync(root);
        await LegacyMdkPackedChecks.RunAsync(root);
        await CheckPartitionsAsync(root, target, xml, startup, Write);
        await Write(xml.Replace("<LDads/>", @"<Cads><VariousControls><IncludePath>..\optional;.</IncludePath></VariousControls></Cads>"));
        var optional = await LegacyMdkService.ConvertAsync(root, target, default);
        Check(optional.IncludeDirectories is ["optional", "Keil"], "Include search order changed.");
        await Write(xml.Replace("main.cpp", "missing.cpp"));
        await RejectAsync("MDK_INPUT", Preview);
        await Write(xml.Replace("</Device>", "</Device><Vendor>GigaDevice</Vendor>"));
        await RejectAsync("MDK_CONFLICT", Preview);
        await Write(xml.Replace("</Device>", "</Device><PackID>GigaDevice.GD32F30x_DFP.2.2.1</PackID>"));
        await RejectAsync("MDK_CONFLICT", Preview);
        await Write(xml.Replace("<LDads/>", "<Cads><VariousControls><Define>STM32F407xx</Define></VariousControls></Cads>"));
        await RejectAsync("MDK_CONFLICT", Preview);
        await Write(xml.Replace("<LDads/>", "<Cads><VariousControls><Define>STM32F10X_HD</Define></VariousControls></Cads>"));
        await RejectAsync("MDK_CONFLICT", Preview);
        await Write(xml.Replace("STM32F103C8", "STM32F103xx"));
        var unknown = await LegacyMdkService.PreviewAsync(root, target with
        {
            Device = "STM32F103xx"
        });
        Check(!ProjectCapabilities.For(unknown).Download, "Shared CMSIS selector enabled download.");
        var binding = new VendorBoardBinding(Path.Combine(root, "bindings"), root, "GD32F303ZG");
        const string uid = "0123456789abcdef80000009";
        await RejectAsync("GD32_MARKING", () => binding.BindAsync("GD32F303ZG", uid, default));
        await RejectAsync("GD32_MARKING", () => binding.BindAsync("GD32F307ZGT6", uid, default));
        var fingerprint = await binding.BindAsync("GD32F303ZGT6", uid, default);
        Check(await binding.LoadAsync(default) == fingerprint, "GD32 DFP short name lost verified suffix.");
        var alternate = new VendorBoardBinding(Path.Combine(root, "bindings"), root, "GD32F307ZG");
        Check(await alternate.LoadAsync(default) == null, "Same-memory GD32 target inherited another marking.");
        await Write(xml.Replace("<LDads/>", "<LDads><ScatterFile>custom.sct</ScatterFile></LDads>"));
        await RejectAsync("MDK_OPTIONS", Preview);
        await Write(xml.Replace(@"..\main.cpp", @"..\..\main.cpp"));
        await RejectAsync("VENDOR_LAYOUT", Preview);
        await Write(xml);
        await File.WriteAllTextAsync(asm, startup.Replace("BLX R0", "BLX R0\nBL ExtraInit"));
        await RejectAsync("MDK_STARTUP", Preview);
        Check(!Directory.Exists(Path.Combine(root, ".studiox")), "MDK preview left files.");
        Console.WriteLine("PASS GBK .uvproj, C51/C251 exclusion, ARM target, firmware offset, custom scatter, dependency and reset guards.");
    }

    private static async Task CheckPartitionsAsync(string root, LegacyMdkTarget target, string xml, string startup,
        Func<string, Task> write)
    {
        var folder = Path.Combine(root, "Keil");
        const string file = "startup_stm32f10x_md.asm";
        var direct = startup.ReplaceLineEndings("\n").Replace("__Vectors DCD", "__Vectors\nDCD")
            .Replace("Reset_Handler PROC", "Reset_Handler\nPROC")
            .Replace("LDR R0, =SystemInit\nBLX R0\nLDR R0, =__main\nBX R0", "BL SystemInit\nB __main");
        await File.WriteAllTextAsync(Path.Combine(folder, file), direct);
        const string hook = """
            <OutputDirectory>..\out\</OutputDirectory><OutputName>image</OutputName>
            <AfterMake><RunUserProg1>1</RunUserProg1>
            <UserProg1Name>fromelf.exe --bin -o ..\out\image.bin ..\out\image.axf</UserProg1Name></AfterMake>
            """;
        var basic = xml.Replace("startup_demo.s", file).Replace("</Device>", "</Device>" + hook);
        await write(basic);
        Task<VendorBuildPlan> Convert() => LegacyMdkService.ConvertAsync(root, target, default);
        var plan = await Convert();
        Check(plan.Mdk is { ExportBinary: true } && plan.Mdk.Startup.Contains("bl SystemInit") &&
            !VendorCMake.RenderStandalone(plan, new()).Contains("fromelf") &&
            LegacyMdkHardware.Restriction(target.Device, plan) == null, "Valid partition or binary conversion lost.");
        var native = plan with
        {
            Mdk = null
        };
        Check(VendorCMake.RenderStandalone(native with
        {
            GccStartup = file
        }, new()).Contains("-ffile-prefix-map=") &&
            !VendorCMake.Render(native, new()).Contains("-ffile-prefix-map="),
            "Path mapping must include vendor MDK exports and leave native vendor builds unchanged.");
        await write(basic.Replace("image.axf", "image.axf &amp; echo unexpected"));
        await RejectAsync("MDK_OPTIONS", Convert);
        await write(basic.Replace("image.axf", "other.axf"));
        await RejectAsync("MDK_OPTIONS", Convert);
        var f1 = Stm32DownloadCatalog.FindProfile("STM32F103C8")!;
        var f4 = Stm32DownloadCatalog.FindProfile("STM32F407ZG")!;
        Check(!LegacyMdkPartition.TryResolve(f1, plan with
        {
            FlashOrigin = 0x08002080,
            FlashBytes = 0x800
        }, out _) &&
            !LegacyMdkPartition.TryResolve(f1, plan with
            {
                FlashOrigin = 0x20000000
            }, out _) &&
            LegacyMdkPartition.TryResolve(f1, plan with
            {
                FlashOrigin = 0x08000000,
                FlashBytes = 0xfc00
            }, out var tail) &&
            tail?.Bytes == 0xfc00, "Reserved F1 page or SRAM guard lost.");
        var iap = plan with
        {
            FlashOrigin = 0x08010000,
            FlashBytes = 0x80000,
            RamBytes = 0x20000
        };
        Check(LegacyMdkPartition.TryResolve(f4, iap, out var window) &&
            window is { Origin: 0x08010000, Bytes: 0x70000 } &&
            !LegacyMdkPartition.TryResolve(f4, iap with
            {
                FlashOrigin = 0x08014000
            }, out _) &&
            !LegacyMdkPartition.TryResolve(f4, iap with
            {
                RamBytes = 0x20008
            }, out _),
            "Partial F4 sectors or invalid SRAM could be written.");
        var path = Path.Combine(folder, "app.sct");
        await write(basic.Replace("<LDads/>", "<LDads><umfTarg>0</umfTarg><ScatterFile>app.sct</ScatterFile></LDads>"));
        const string scatter = """
            ; single execution region
            LR_IROM1 0x08004000 0xB000 {
              ER_IROM1 0x08004000 0xB000 {
                *.o (RESET, +First)
                *(InRoot$$Sections)
                .ANY (+RO)
                .ANY (+XO)
              }
              RW_IRAM1 0x20000400 0x4800 { .ANY (+RW +ZI) }
            }
            """;
        await File.WriteAllTextAsync(path, scatter);
        var adjusted = await Convert();
        Check(adjusted is { FlashOrigin: 0x08004000, FlashBytes: 0xB000, RamOrigin: 0x20000400, RamBytes: 0x4800 },
            "Scatter windows not preserved.");
        await File.WriteAllTextAsync(path, scatter.Replace("0xB000", "0x10000"));
        await RejectAsync("MDK_MEMORY", Convert);
        await File.WriteAllTextAsync(path, scatter.Replace("0x4800", "UNINIT 0x4800"));
        await RejectAsync("MDK_SCATTER", Convert);
        await write(xml);
        Console.WriteLine("PASS split startup labels, static Scatter, fromelf, F103 pages, F407 erase envelope and SRAM guard.");
    }

    // 只在独立副本中模拟用户修改 Keil 工程。验证固件凭据时不查询或连接硬件。
    public static async Task<int> RunAsync(string runtime, string output, string[] examples)
    {
        output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        var sources = examples.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).ToArray();
        Check(sources.Length > 0 && !Path.Exists(output) && sources.All(source => Directory.Exists(source) &&
            !output.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)),
            "Provide a new output directory outside all MDK example directories.");
        var data = Path.Combine(output, "data");
        Directory.CreateDirectory(data);
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var builds = new BuildService(catalog, userDataDirectory: data);
        var inspector = new ProjectDirectoryInspector(new CubeMxImportService(catalog));
        for (var i = 0; i < sources.Length; i++)
        {
            var root = Path.Combine(output, "旧工程 " + i);
            await ProjectSourceSnapshot.CopyAsync(sources[i], root, default);
            await CheckProjectAsync(root, inspector, builds, new OpenOcdService(catalog));
        }
        return 0;
    }

    private static async Task CheckProjectAsync(string root, ProjectDirectoryInspector inspector, BuildService builds,
        OpenOcdService downloads)
    {
        const string edited = "SX_MDK_EDITED";
        const string ignored = "SX_UNUSED_LEGACY_MACRO";
        string Local(string relative) => PathBoundary.Resolve(root, relative);
        Task<string> InputsAsync() => ProjectSourceSnapshot.HashAsync(root, false, default);

        var original = await InputsAsync();
        var open = await inspector.InspectAsync(root);
        if (open.Existing != null || open.Mdk is not [var target])

        {
            throw new InvalidOperationException($"Expected a single MDK target in {root}.");
        }
        var descriptor = Local(target.File);
        var cmake = Local("CMakeLists.txt");
        var preview = await LegacyMdkService.PreviewAsync(root, target, default);
        Check(!Directory.Exists(Local(".studiox")) && !Directory.Exists(Local(".build")) &&
            await InputsAsync() == original, "MDK inspection or preview wrote project files.");
        await CheckTargetSelectionAsync(root, descriptor, inspector, target);
        var project = await VendorProjectService.ImportAsync(root, preview);
        Check(project.Kind == ProjectKind.Vendor && project.Vendor is { Generator: "Keil MDK", StandaloneCMake: true } vendor &&
            vendor.ConfigurationFile == target.File && vendor.TargetName == target.Name, "Incorrect MDK identity.");
        Check(File.Exists(cmake) && OriginalInputs(root) == original, "Opening did not safely generate CMake.");
        var capabilities = ProjectCapabilities.For(project);
        Check(capabilities.Build && capabilities.Download == capabilities.Debug &&
            capabilities.Download != project.Vendor!.MdkBuildOnly, "Inconsistent MDK hardware capabilities.");
        Check((ProjectConfigurationLauncher.For(project) != null) == (project.Vendor!.CubeMxFile != null),
            "Wrong configuration launcher for MDK project.");
        if (project.Vendor.CubeMxFile is { } cube)

        {
            Check((await VendorProjectService.ConfigurationForEditorAsync(root, project, default)).Path == Local(cube),
                            "CubeMX configuration launcher lost its original .ioc file.");
        }
        var first = await VerifyBuildAsync(project, await InputsAsync());
        var adapter = Local(".build/mdk-fp.c");
        if ((await File.ReadAllTextAsync(cmake)).Contains("add_library(mdk_fp STATIC", StringComparison.Ordinal))
        {
            // 适配库只有在默认档位时才使用自己的体积优化，显式设置仍需通过全工程命令校验。
            await CheckAdapterAsync("-Os", "-g3");
            await builds.SaveSettingsAsync(root, new(Optimization: CompilerOptimization.O2, DebugInfo: CompilerDebugInfo.Standard));
            first = await VerifyBuildAsync(project, await InputsAsync());
            await CheckAdapterAsync("-O2", "-g2");
        }
        var configuration = await downloads.ConfigurationAsync(root);
        Check((configuration != null) == capabilities.Download, "Project capability disagrees with checked device configuration.");
        if (configuration != null)

        {
            await downloads.SaveOptionsAsync(root, configuration.Options with
            {
                Serial = "MDK_TARGET_TEST"
            });
        }

        // 只改隔离副本里的 MDK，不能影响已转换工程的构建凭据、探针选择和宏。
        var before = await File.ReadAllBytesAsync(descriptor);
        try
        {
            var document = VendorProjectInspector.ParseXml(before, target.File);
            Define(document.Root!.Element("Targets")!.Elements("Target").Single(), ignored);
            document.Save(descriptor);
            await builds.RequireCurrentArtifactsAsync(root, project, first);
            var review = await inspector.InspectAsync(root, review: true);
            Check(review.Existing == project && review.Mdk == null && review.Warning == null, "Review returned to MDK.");
            if (configuration != null)

            {
                Check(await downloads.ConfigurationAsync(root) is { Options.Serial: "MDK_TARGET_TEST" }, "Probe identity lost.");
            }

            await File.AppendAllTextAsync(cmake, $"\ntarget_compile_definitions(firmware PRIVATE {edited}=1)\n");
            await RejectAsync("BUILD_HISTORY_STALE", () => builds.RequireCurrentArtifactsAsync(root, project, first));
            await VerifyBuildAsync(project, await InputsAsync(), edited, ignored);
        }
        finally
        {
            await File.WriteAllBytesAsync(descriptor, before);
        }
        Check(OriginalInputs(root) == original, "Source files changed during conversion.");
        Console.WriteLine($"PASS {project.DeviceId} {target.File}: root CMake, user macros, independent build, target selection and rejected commands.");

        async Task CheckAdapterAsync(string optimization, string debug)
        {
            using var db = JsonDocument.Parse(await File.ReadAllBytesAsync(Local(".build/compile_commands.json")));
            var row = db.RootElement.EnumerateArray().Single(command =>
                HostPlatform.PathComparer.Equals(Path.GetFullPath(command.GetProperty("file").GetString()!), adapter));
            var flags = CMakeCommandLine.Split(row.GetProperty("command").GetString()!);
            Check(flags.LastOrDefault(a => a.StartsWith("-O", StringComparison.Ordinal)) == optimization &&
                flags.Contains(debug), "Unexpected floating-point adapter compiler options.");
        }

        async Task<BuildReport> VerifyBuildAsync(ProjectManifest expected, string inputs,
            string? required = null, string? forbidden = null)
        {
            var report = await builds.BuildAsync(root);
            Check(report.Success, report.Log);
            await builds.RequireCurrentArtifactsAsync(root, expected, report);
            Check(report.Artifacts.Select(Path.GetExtension).ToHashSet().IsSupersetOf([".bin", ".elf", ".hex", ".map"]),
                "Incomplete firmware outputs.");
            var layout = await VendorProjectService.ReadMemoryAsync(root, expected, default);
            var image = await File.ReadAllBytesAsync(Local(".build/firmware.bin"));
            var reset = BitConverter.ToUInt32(image, 4);
            Check(BitConverter.ToUInt32(image, 0) == layout.RamOrigin + layout.RamBytes &&
                (reset & 1) == 1 && reset >= layout.FlashOrigin && reset - layout.FlashOrigin < image.Length &&
                image.Length <= layout.FlashBytes, "Invalid stack, reset vector or flash layout.");
            var reopened = await inspector.InspectAsync(root);
            Check(reopened.Existing == expected && reopened.Mdk == null && reopened.Warning == null,
                "Reopening lost the saved MDK target. " + reopened.Warning);
            Check(await InputsAsync() == inputs, "Import or build modified MDK project inputs.");
            using var db = JsonDocument.Parse(await File.ReadAllBytesAsync(Local(".build/compile_commands.json")));
            var entry = db.RootElement.EnumerateArray().Single(row =>
                Path.GetFullPath(row.GetProperty("file").GetString()!).Equals(Local(expected.EntryFile!), StringComparison.OrdinalIgnoreCase));
            foreach (var text in new[] { await File.ReadAllTextAsync(cmake), entry.GetRawText() })

            {
                Check((required == null || text.Contains(required, StringComparison.Ordinal)) &&
                                    (forbidden == null || !text.Contains(forbidden, StringComparison.Ordinal)),
                                    "User CMake definitions disagree with the entry's compilation command.");
            }
            return report;
        }
    }

    private static async Task CheckTargetSelectionAsync(string root, string descriptor,
        ProjectDirectoryInspector inspector, LegacyMdkTarget target)
    {
        const string secondName = "StudioX Second";
        const string switched = "SX_MDK_SWITCHED";
        var before = await File.ReadAllBytesAsync(descriptor);
        var xml = VendorProjectInspector.ParseXml(before, target.File);
        var selected = xml.Root!.Element("Targets")!.Elements("Target").Single();
        var second = new XElement(selected);
        second.SetElementValue("TargetName", secondName);
        Define(second, switched);
        selected.AddAfterSelf(second);
        // 原厂 HAL 工程按 Target 名称标记 CMSIS CORE 归属，另一个目标也需同样的隐式头文件。
        foreach (var info in xml.Descendants("targetInfo").Where(n => (string?)n.Attribute("name") == target.Name).ToArray())
        {
            var copy = new XElement(info);
            copy.SetAttributeValue("name", secondName);
            info.AddAfterSelf(copy);
        }
        try
        {
            xml.Save(descriptor);
            var review = await inspector.InspectAsync(root, review: true);
            var targets = review.Mdk ?? throw new InvalidOperationException("No targets available on review.");
            Check(targets.Count == 2 && targets.Any(t => t.Name == target.Name), "Missing original target.");
            var alternative = targets.Single(t => t.Name == secondName && t.File == target.File);
            var next = await LegacyMdkService.PreviewAsync(root, alternative, default);
            Check(next.Vendor?.TargetName == secondName &&
                (await LegacyMdkService.ConvertAsync(root, alternative, default)).Defines.Contains(switched),
                "Wrong target selected before conversion.");
            var common = second.Element("TargetOption")!.Element("TargetCommonOption")!;
            if (common.Element("BeforeMake") is null)
            {
                common.Add(new XElement("BeforeMake"));
            }
            var hook = common.Element("BeforeMake")!;
            hook.SetElementValue("RunUserProg1", "1");
            hook.SetElementValue("UserProg1Name", "studiox-disabled-command");
            xml.Save(descriptor);
            await RejectAsync("MDK_OPTIONS", () => LegacyMdkService.PreviewAsync(root, alternative, default));
            hook.SetElementValue("RunUserProg1", "0");
            second.SetElementValue("TargetName", target.Name);
            xml.Save(descriptor);
            await RejectAsync("MDK_TARGET", () => inspector.InspectAsync(root, review: true));
            Check(!File.Exists(Path.Combine(root, "CMakeLists.txt")) && !File.Exists(Path.Combine(root, ".studiox/project.json")),
                "Rejected target left project files.");
        }
        finally
        {
            await File.WriteAllBytesAsync(descriptor, before);
        }
    }

    private static void Define(XElement target, string name)
    {
        var arm = target.Element("TargetOption")!.Element("TargetArmAds")!;
        if (arm.Element("Cads") is null)
        {
            arm.Add(new XElement("Cads"));
        }
        var cads = arm.Element("Cads")!;
        if (cads.Element("VariousControls") is null)
        {
            cads.Add(new XElement("VariousControls"));
        }
        var controls = cads.Element("VariousControls")!;
        var previous = controls.Element("Define")?.Value;
        controls.SetElementValue("Define", string.IsNullOrWhiteSpace(previous) ? name : previous + "," + name);
    }

    private static async Task RejectAsync(string code, Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (StudioXException ex) when (ex.Code == code)
        {
            return;
        }
        throw new InvalidOperationException("Expected " + code);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
