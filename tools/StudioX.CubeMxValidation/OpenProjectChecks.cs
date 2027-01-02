using StudioX.Engine;
using StudioX.Foundation;

internal static class OpenProjectChecks
{
    public static async Task<int> RunAsync(string runtime, string output, string[] examples)
    {
        var root = Path.GetFullPath(output);
        if (Directory.Exists(root))
        {
            throw new InvalidOperationException("Choose a new validation directory.");
        }
        Directory.CreateDirectory(root);
        ToolWorkspace.Configure(Path.Combine(root, "data"));
        await ConfigurationLauncherChecks.RunAsync(Path.Combine(root, "launchers"));
        var cube = new CubeMxImportService(new ToolsetCatalog(Path.Combine(runtime, "toolsets")));
        var inspector = new ProjectDirectoryInspector(cube);
        await LegacyMdkChecks.CheckDiscoveryAsync(Path.Combine(root, "旧工程"), inspector);
        var folder = Directory.CreateDirectory(Path.Combine(root, "中文 空目录")).FullName;
        async Task Reject(string code, bool review = false)
        {
            try
            {
                await inspector.InspectAsync(folder, review);
            }
            catch (StudioXException error) when (error.Code == code)
            {
                return;
            }
            throw new InvalidOperationException("Expected " + code);
        }
        void Check(bool ok, string message)
        {
            if (!ok)
            {
                throw new InvalidOperationException(message);
            }
        }
        async Task Write(string file, string text)
        {
            var path = Path.Combine(folder, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, text);
        }

        await Write("CMakeLists.txt", "message(FATAL_ERROR wrong_project)");
        await Write("examples/ignored.ioc", "Mcu.CPN=STM32F407ZGT6");
        await Reject("PROJECT_UNKNOWN");
        await Write("test.ioc", "Mcu.CPN=STM32F407ZGT6");
        await Reject("CUBEMX_LAYOUT");
        await Write("cmake/stm32cubemx/CMakeLists.txt", "# fixture");
        await Write("cmake/gcc-arm-none-eabi.cmake", "# fixture");
        var first = await inspector.InspectAsync(folder);
        Check(first is { CubeMx.Device: "STM32F407ZGT6", Existing: null } &&
            !Directory.Exists(Path.Combine(folder, ".studiox")), "First selection should only inspect.");
        var previous = await cube.ApplyInspectionAsync(first.CubeMx!, null, null, "Release");
        await ImportedBuildGuardChecks.VerifyAsync(folder, previous, "cmake/stm32cubemx/CMakeLists.txt");
        Check(await inspector.InspectAsync(folder) is { Existing.CubeMx.BuildType: "Release", CubeMx: null }, "Unexpected reimport");
        Check((await inspector.InspectAsync(folder, review: true)).CubeMx is not null, "Cannot change preset");
        await Write("test.ioc", "Mcu.CPN=STM32G431CBT6");
        var changed = await inspector.InspectAsync(folder);
        Check(changed.CubeMx?.Device == "STM32G431CBT6" && changed.Existing == previous &&
            await ProjectService.ReadAsync(folder) == previous, "Refresh before confirmation");
        File.Move(Path.Combine(folder, "CMakeLists.txt"), Path.Combine(folder, "CMakeLists.incomplete"));
        Check(await inspector.InspectAsync(folder) is { Existing.DeviceId: "STM32F407ZGT6", CubeMx: null, Warning: not null },
            "Incomplete regeneration should allow opening the existing project for repair");
        await Reject("CUBEMX_LAYOUT", review: true);
        await Write("test.gdc", "MCUPartNo=GD32F307VCT6");
        await JsonStore.WriteAsync(Path.Combine(folder, ".studiox/project.json"), new ProjectManifest(
            1, "Board", "fixture", "1.0.0", "", "Board", "demo", "arm.gnu", "1.0.0", "arm-gnu-15.2.rel1"));
        Check((await inspector.InspectAsync(folder)).Existing?.Kind == ProjectKind.Pack, "Manifest precedence");
        await Write(".studiox/project.json", "{\"formatVersion\":9}");
        await Reject("PROJECT_FORMAT");

        folder = Path.Combine(root, "GD32");
        await Write("board.gdc", "FileVersion=2\nMCUPartNo=GD32F307VCT6");
        await Reject("VENDOR_FORMAT");
        await Write("board.gdc", "FileVersion=1\nMCUPartNo=GD32F307VCT6\n[<Data>]\nMCUPartNo=ignored");
        await Write(".settings/com.gigadevice.utils.prefs", "mcu.target=GD32F307VCT6");
        Check((await inspector.InspectAsync(folder)).Vendor?.DeviceSources.Count == 2, "GD32 preferences");
        await Write(".cproject", """
            <cproject><sourceEntries>
              <entry kind="sourcePath" name="firmware"/><entry kind="sourcePath" name="gcc_startup"/>
              <entry kind="sourcePath" name="firmware"/><entry kind="sourcePath" name="../external"/>
            </sourceEntries></cproject>
            """);
        Directory.CreateDirectory(Path.Combine(folder, "firmware"));
        Check((await inspector.InspectAsync(folder)).Vendor?.MissingSourceDirectories is ["gcc_startup"],
            "GD32 source directory check must stay local and only report missing directories");
        await Write(".cproject", "<cproject><option superClass=\"com.gigadevice.mbs.arm.option.targetMcu.partNo\" value=\"GD32F307ZGT6\"/></cproject>");
        await Reject("VENDOR_CONFLICT");
        await Write("second.atwp", "<Root/>");
        await Reject("PROJECT_AMBIGUOUS");
        folder = Path.Combine(root, "AT32");
        await Write("demo.ATWP", "<Root><MCUInfo><MCUName>AT32F423VCT7</MCUName></MCUInfo></Root>");
        await Write("project/MDK_V5/demo.uvprojx", "<Project><Targets><Target><TargetOption><TargetCommonOption>" +
            "<Device>-AT32F423VCT7</Device><Vendor>ArteryTek</Vendor></TargetCommonOption></TargetOption></Target></Targets></Project>");
        Check((await inspector.InspectAsync(folder)).Vendor?.DeviceSources.Count == 2, "Artery cross-check");
        await Write("demo.ATWP", "<!DOCTYPE Root><Root/>");
        await Reject("VENDOR_FILE");
        folder = Path.Combine(root, "PY32");
        await Write("example.pysprj", """{"version":7,"version":6,"chip":"PY32F030K28T6"}""");
        await Reject("VENDOR_FORMAT");
        await Write("example.pysprj", """{"version":6,"vendor":"Puya","series":"PY32F030","chip":"PY32F030K28T6-E"}""");
        Check((await inspector.InspectAsync(folder)).Vendor?.DeclaredDevice == "PY32F030K28T6-E", "Dropped part suffix");
        await Write("example.pysprj", """{"version":6,"chip":"PY32F030K28T6","chip":"PY32F030K28T6-E"}""");
        await Reject("VENDOR_CONFLICT");
        await Write("example.pysprj", """{"version":6,"chip":"PY32F003F18P6","series":"PY32F030","flashSize":"0x10000"}""");
        await Reject("VENDOR_CONFLICT");
        await Write("example.pysprj", """{"version":6,"chip":"PY32F030K28U6TR","series":"PY32F002A"}""");
        await Reject("VENDOR_CONFLICT");
        await Write("example.pysprj", """{"version":6,"chip":"PY32F030K28U6TR","series":"PY32F0xx"}""");
        Check((await inspector.InspectAsync(folder)).Vendor?.DeclaredDevice == "PY32F030K28U6TR", "Generic family lost PY32 chip");
        await Write("example.pysprj", """{"version":6,"chip":"PY32F003F18P6","flashSize":"0x10000","flashSize":"0x10000"}""");
        await Reject("VENDOR_CONFLICT");
        Check(!Directory.Exists(Path.Combine(folder, ".studiox")), "Unexpected vendor manifest");
        Console.WriteLine("PASS folder routing, manifest precedence, preview, refresh, conflicts, unsafe XML and PY32 suffix.");

        const string chip = """{"version":6,"chip":"PY32F030K28U6TR","flashSize":"0x10000","ramSize":"0x2000"}""";
        const string mdk = """
            <Project><Targets><Target><TargetOption><TargetCommonOption>
            <Device>PY32F030K28U6TR</Device><Cpu>IRAM(0x20000000,0x2000) IROM(0x08000000,0x10000) CPUTYPE("Cortex-M0+")</Cpu>
            </TargetCommonOption><TargetArmAds><Cads><VariousControls><Define>PY32F030x8</Define>
            </VariousControls></Cads></TargetArmAds></TargetOption><Groups><Group><Files>
            <File><FilePath>../src/main.c</FilePath><FileType>1</FileType></File>
            <File><FilePath>startup_py32f030.s</FilePath><FileType>2</FileType></File>
            </Files></Group></Groups></Target></Targets></Project>
            """;
        const string linker = "MEMORY {\nFLASH (rx) : ORIGIN = 0x08000000, LENGTH = 64K\nRAM (rw) : ORIGIN = 0x20000000, LENGTH = 8K\n}";
        const string targetPath = "MDK-ARM/test.uvprojx";
        await Write("example.pysprj", chip);
        await Write("src/main.c", "int main(void) { while (1) {} }");
        await Write("GCC/startup_py32f030.s", ".syntax unified\n.cpu cortex-m0plus\nReset_Handler:\n");
        await Write("GCC/test.ld", linker);
        await Write(targetPath, mdk);
        var descriptor = (await inspector.InspectAsync(folder)).Vendor!;
        var preview = await VendorProjectService.PreviewAsync(folder, descriptor);
        foreach (var suffix in new[] { "", "TU" })
        {
            await Write(targetPath, mdk.Replace("U6TR", "U6" + suffix));
            var packaged = await VendorProjectService.PreviewAsync(folder, (await inspector.InspectAsync(folder)).Vendor!);
            Check(packaged.DeviceId == "PY32F030K28U6TR", "Packaging changed the original PY32Studio order code");
        }
        await Write(targetPath, mdk.Replace("U6TR", "U6-E"));
        await Reject("VENDOR_CONFLICT");
        await Write(targetPath, mdk.Replace("U6TR", "T6TR"));
        await Reject("VENDOR_CONFLICT");
        Check(!VendorProjectInspector.SamePart("PY32F003F17U6TR", "PY32F003F17U6"), "Unverified PY32 packaging");
        async Task RejectImport(string code)
        {
            try
            {
                await VendorProjectService.ImportAsync(folder, preview);
            }
            catch (StudioXException error) when (error.Code == code)
            {
                Check(!Directory.Exists(Path.Combine(folder, ".studiox")) &&
                    !File.Exists(Path.Combine(folder, "CMakeLists.txt")), "Failed import modified the source folder");
                return;
            }
            throw new InvalidOperationException("Expected rejected import " + code);
        }
        // 预览与落盘之间外部工具可能替换文件。每次导入都须重新读取。
        await Write(targetPath, mdk.Replace("../src/", "../../src/"));
        await RejectImport("VENDOR_LAYOUT");
        await Write(targetPath, mdk.Replace("<Device>", "<RunUserProg1>1</RunUserProg1><Device>"));
        await RejectImport("VENDOR_LAYOUT");
        await Write(targetPath, mdk.Replace("PY32F030x8", "PY32F030x6"));
        await RejectImport("VENDOR_CONFLICT");
        await Write(targetPath, mdk.Replace("PY32F030x8", "PY32F003x8"));
        await RejectImport("VENDOR_CONFLICT");
        await Write(targetPath, mdk);
        await Write("GCC/test.ld", linker + "\nINCLUDE external.ld");
        await RejectImport("VENDOR_LINKER");
        await Write("GCC/test.ld", linker);
        await Write("example.pysprj", chip.Replace("0x10000", "0x8000"));
        await RejectImport("VENDOR_CONFLICT");
        await Write("example.pysprj", chip);
        // 旧版只保存厂商关联，首次迁移仍需核对器件、入口和导出完整性。
        var saved = preview with
        {
            Vendor = preview.Vendor! with
            {
                CMakeTarget = null
            }
        };
        var manifestPath = Path.Combine(folder, ".studiox/project.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        await JsonStore.WriteAsync(manifestPath, saved);
        await Write("example.pysprj", chip.Replace("U6TR", "T6TR"));
        Check(await inspector.InspectAsync(folder) is { Existing: not null, Warning: not null, Vendor: null },
            "Conflicting generation should open for repair.");
        await Write(targetPath, mdk.Replace("U6TR", "T6TR"));
        File.Move(Path.Combine(folder, "example.pysprj"), Path.Combine(folder, "已更名.pysprj"));
        var refresh = await inspector.InspectAsync(folder);
        Check(refresh.Vendor?.DeclaredDevice == "PY32F030K28T6TR" && await ProjectService.ReadAsync(folder) == saved,
            "Refreshing a vendor project must wait for confirmation");
        var updated = await VendorProjectService.PreviewAsync(folder, refresh.Vendor!);
        Check(updated.Name == "已更名" && updated.Vendor?.StandaloneCMake == true &&
            await ProjectService.ReadAsync(folder) == saved, "Vendor migration changed files during preview");

        // 外部工具先更新清单，随后生成新入口，也可能保留旧版源文件。
        await Write(BuildReceipt.RelativePath, "old receipt");
        var receipt = Path.Combine(folder, BuildReceipt.RelativePath);
        await Write(targetPath, mdk.Replace("U6TR", "T6TR").Replace("../src/main.c", "../Application/main.c"));
        var partial = await inspector.InspectAsync(folder);
        Check(partial is { Warning: not null, Vendor: null } && partial.Existing == saved &&
            await ProjectService.ReadAsync(folder) == saved && File.Exists(receipt),
            "An incomplete entry move must preserve the existing project for repair");
        await Write("Application/main.c", "int main(void) { while (1) {} }");
        var moved = await inspector.InspectAsync(folder);
        Check(moved is { Vendor: not null, Warning: null } && moved.Existing == saved &&
            await ProjectService.ReadAsync(folder) == saved && File.Exists(receipt),
            "Opening a new entry must propose a refresh without modifying the manifest or receipt");
        var proposed = await VendorProjectService.PreviewAsync(folder, moved.Vendor!);
        Check(proposed == (updated with
        {
            EntryFile = "Application/main.c"
        }), "Only the entry path changed");
        var replacement = await VendorProjectService.ImportAsync(folder, proposed, saved);
        var reopened = await inspector.InspectAsync(folder);
        var cmake = Path.Combine(folder, "CMakeLists.txt");
        Check(reopened is { Vendor: null, Warning: null } && reopened.Existing == replacement && !File.Exists(receipt) &&
            replacement.Vendor?.StandaloneCMake == true && File.Exists(cmake),
            "Migration must invalidate old firmware and reopen using root CMake");
        var graphical = Path.Combine(folder, "已更名.pysprj");
        Check((await VendorProjectService.ConfigurationForEditorAsync(folder, replacement, default)).Path == graphical,
            "Conversion lost the PY32Studio launcher.");
        await File.AppendAllTextAsync(cmake, "\n# user changes\n");
        await Write(targetPath, "<unreadable");
        File.Delete(graphical);
        var independent = await inspector.InspectAsync(folder, review: true);
        Check(independent is { Vendor: null, Mdk: null, Warning: null } && independent.Existing == replacement &&
            (await File.ReadAllTextAsync(cmake)).Contains("# user changes"), "Reopen depended on vendor files.");
        await VendorProjectService.CheckAsync(folder, replacement, default);
        await ImportedBuildGuardChecks.VerifyAsync(folder, replacement, "CMakeLists.txt");
        Console.WriteLine("PASS vendor safety, interrupted export, renamed configuration, migration and independent CMake.");

        // 真实示例只读。仅对厂商指定的示例根做批量检查，正式识别器不会向下搜索。
        var report = new List<string>();
        int conflicts = 0;
        foreach (var source in examples)
        {
            foreach (var path in Directory.EnumerateFiles(source, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                var dir = Path.GetDirectoryName(path)!;
                var extension = Path.GetExtension(path).ToLowerInvariant();
                if (extension is not (".atwp" or ".pysprj" or ".gdc") ||
                    extension == ".gdc" && !File.Exists(Path.Combine(dir, ".cproject")))
                {
                    continue;
                }
                try
                {
                    var info = (await inspector.InspectAsync(dir)).Vendor ?? throw new InvalidOperationException(path);
                    report.Add($"OK\t{info.DeclaredDevice}\t{info.DeviceSources.Count}\t{path}");
                }
                catch (StudioXException ex) when (ex.Code == "VENDOR_CONFLICT")
                {
                    conflicts++;
                    report.Add($"CONFLICT\t{ex.Message}\t{path}");
                }
            }
        }
        await File.WriteAllLinesAsync(Path.Combine(root, "examples.tsv"), report);
        Console.WriteLine($"Vendor samples checked {report.Count}, declared devices {report.Count - conflicts}, conflicts blocked {conflicts}.");
        return 0;
    }
}
