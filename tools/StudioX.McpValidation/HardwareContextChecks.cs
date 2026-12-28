using System.Text.Json;
using StudioX.Application;
using StudioX.Application.Mcp;
using StudioX.Engine;
using StudioX.Engine.Arduino;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>通过真实 MCP 会话读取孤立工程。空运行时和拒绝授权的宿主不能用来获取工具或设备。</summary>
internal static class HardwareContextChecks
{
    public static async Task RunAsync(string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("Use a new hardware-context report directory.");
        }
        var project = Path.Combine(output, "fixture");
        var checks = new List<string>();
        void Check(bool ok, string name)
        {
            if (!ok)
            {
                throw new InvalidOperationException(name);
            }
            checks.Add(name);
            Console.WriteLine("PASS " + name);
        }
        string PathOf(string path) => Path.Combine(project, path);
        var fingerprint = new string('A', 64);
        var manifest = new ProjectManifest(1, "hardware-context", "offline.agm", "1.0.0", fingerprint,
            "AG32VF303CCT6", "blank", "agm.agrv", "1.0.0", "agrv-gcc-11.1.0",
            Logic: new("AGRV2KL48", "logic/user_logic.v", "logic/pins.ve"), PinMapping: new("AGRV2KL48"));
        await JsonStore.WriteAsync(PathOf(".studiox/project.json"), manifest);
        Directory.CreateDirectory(PathOf("logic"));
        Directory.CreateDirectory(PathOf("src"));
        await File.WriteAllTextAsync(PathOf("src/main.c"), "// DO_NOT_EMIT\n");
        var device = new DeviceDefinition(manifest.DeviceId, "DO_NOT_EMIT", "riscv", 0x80000000, 262144,
            0x20000000, 131072, manifest.ToolsetId, manifest.ToolsetVersion, manifest.CompilerId, [], [], [], [],
            "link.ld", [], [], [new("blank", "blank", "DO_NOT_EMIT", "src/main.c")]);
        var pack = new PackManifest(1, manifest.PackId, manifest.PackVersion, "DO_NOT_EMIT", "AGM", [device]);
        await JsonStore.WriteAsync(PathOf("device/manifest.json"), pack);
        await using var services = new WorkbenchService(Path.Combine(output, "empty-runtime"), Path.Combine(output, "user-data"));
        await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, project,
            new DenyStudioXMcpAuthorizer(), includePlugins: false));
        async Task<JsonElement> Read(string tag)
        {
            var json = await session.CallToolAsync("hardware_context", "{}");
            if (json.Length > 16000 || json.Contains("DO_NOT_EMIT") || json.Contains(output))

            {
                throw new InvalidOperationException("Hardware context included raw text, local paths or unbounded output.");
            }
            await File.WriteAllTextAsync(Path.Combine(output, tag + ".json"), json);
            return JsonSerializer.Deserialize<JsonElement>(json);
        }
        static JsonElement Data(JsonElement result, string key) => result.GetProperty(key).GetProperty("data");
        static string? Status(JsonElement result, string key) => Data(result, key).GetProperty("status").GetString();
        var before = await Read("before");
        Check(!before.GetProperty("hardwareProbed").GetBoolean() && Status(before, "components") == "missing" &&
            Status(before, "build") == "missing" && Status(before, "ag32") == "missing", "Missing evidence stays missing without hardware or tools");
        const string ve = """
            # DO_NOT_EMIT
            HSECLK 8
            SYSCLK 200
            BUSCLK 100
            GPIO0_1 PIN_8:OUTPUT
            GPIO1_1 local_signal
            #@StudioX:INTERCONNECT 1
            # link enable INPUT 0 0 GPIO2_0 0
            GPIO2_0 sx_link_enable_0
            #@StudioX:INTERCONNECT END
            #@StudioX:SOFT_IP 1 regs Registers AHB 2 local
            """;
        await File.WriteAllTextAsync(PathOf("logic/pins.ve"), ve);
        await File.WriteAllTextAsync(PathOf("logic/user_logic.v"), "// DO_NOT_EMIT\n");
        await JsonStore.WriteAsync(PathOf(ProjectBuildSettings.RelativePath), new ProjectBuildSettings(Optimization: CompilerOptimization.O2));
        await JsonStore.WriteAsync(PathOf(".studiox/toolchain.lock.json"), new ToolchainLock(1, manifest.ToolsetId, manifest.ToolsetVersion, fingerprint));
        Directory.CreateDirectory(PathOf(".build"));
        await File.WriteAllTextAsync(PathOf(".build/firmware.bin"), "offline image");
        var receipt = new
        {
            project = manifest,
            toolFingerprint = fingerprint,
            sourceStamp = fingerprint,
            images = new[] { new { relativePath = ".build/firmware.bin", format = "bin", sha256 = fingerprint } }
        };
        await JsonStore.WriteAsync(PathOf(".build/studiox-build-receipt.json"), receipt);
        var image = new FileInfo(PathOf(".build/firmware.bin"));
        var memory = new
        {
            project = manifest,
            analysisVersion = SavedBuildEvidence.MemoryVersion,
            inputs = new[] { new { relativePath = ".build/firmware.bin", image.Length, modifiedUtc = image.LastWriteTimeUtc } },
            report = new BuildMemoryReport([new("DO_NOT_EMIT", "Debug", DateTime.UtcNow, [new("RAM", 0x20000000, 131072, 1024)])], "DO_NOT_EMIT")
        };
        await JsonStore.WriteAsync(PathOf(SavedBuildEvidence.MemoryPath), memory);
        static Dictionary<string, DateTime> Files(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.GetLastWriteTimeUtc);
        var files = Files(project);
        var saved = await Read("saved");
        var ag = Data(saved, "ag32");
        Check(Status(saved, "components") == "partial" && Status(saved, "build") == "unverified" &&
            Data(saved, "compile").GetProperty("optimization").GetString() == "O2" &&
            Data(saved, "device").GetProperty("ram").GetProperty("bytes").GetInt32() == 131072, "Declared memory, partial locks and unverified build evidence");
        Check(ag.GetProperty("pins")[0].GetProperty("pin").GetInt32() == 8 &&
            ag.GetProperty("clock").GetProperty("status").GetString() == "configured" &&
            ag.GetProperty("clock").GetProperty("sysMhz").GetDecimal() == 200 &&
            ag.GetProperty("links")[0].GetProperty("gpio").GetString() == "GPIO2_0" &&
            ag.GetProperty("manualGpioCount").GetInt32() == 1, "VE pad, clock, direct GPIO and managed link");
        Check(ag.GetProperty("ahb").GetProperty("words")[1].GetProperty("offset").GetInt32() == 4 &&
            ag.GetProperty("ipEstimate").GetProperty("lut").GetInt32() > 0 &&
            ag.GetProperty("generatedIpBlock").GetString() == "unverified", "AHB offsets and estimated IP cost do not imply generated logic");
        Check(files.OrderBy(p => p.Key).SequenceEqual(Files(project).OrderBy(p => p.Key)), "Read leaves project files unchanged");
        Check(Status(saved, "memory") == "historical" &&
            Data(saved, "memory").GetProperty("targets")[0].GetProperty("regions")[0].GetProperty("used").GetInt32() == 1024,
            "Historical memory evidence has a distinct status and no raw log");
        await JsonStore.WriteAsync(PathOf(SavedBuildEvidence.MemoryPath), memory with
        {
            analysisVersion = 0
        });
        Check(Status(await Read("old-memory"), "memory") == "stale", "Obsolete memory analysis is not reported as current history");
        await JsonStore.WriteAsync(PathOf(".build/studiox-build-receipt.json"), receipt with
        {
            sourceStamp = ""
        });
        await JsonStore.WriteAsync(PathOf(SavedBuildEvidence.MemoryPath), memory);
        var unstamped = await Read("unstamped");
        Check(Status(unstamped, "build") == "stale" && Status(unstamped, "memory") == "stale",
            "A withdrawn source stamp invalidates the memory report");
        await JsonStore.WriteAsync(PathOf(".build/studiox-build-receipt.json"), receipt);
        await JsonStore.WriteAsync(PathOf(SavedBuildEvidence.MemoryPath), memory);
        var stamp = File.GetLastWriteTimeUtc(PathOf("device/manifest.json"));
        await JsonStore.WriteAsync(PathOf("device/manifest.json"), pack with
        {
            Devices = [device with { FlashBytes = 1024 }]
        });
        File.SetLastWriteTimeUtc(PathOf("device/manifest.json"), stamp);
        var wrong = await Read("wrong-device");
        Check(Status(wrong, "device") == "mismatch" && Status(wrong, "build") == "stale" && Status(wrong, "memory") == "stale" &&
            !Data(wrong, "ag32").TryGetProperty("ahb", out _), "A conflicting AG32 profile invalidates the binding even with preserved timestamps");
        await JsonStore.WriteAsync(PathOf("device/manifest.json"), pack with
        {
            Devices = [null!]
        });
        var damaged = await Read("damaged-device");
        Check(Status(damaged, "device") == "invalid" && Status(damaged, "components") == "invalid" &&
            Status(damaged, "compile") == "configured", "Damaged device entries leave unrelated evidence available");
        await JsonStore.WriteAsync(PathOf("device/manifest.json"), pack);
        File.Move(PathOf("logic/user_logic.v"), PathOf("logic/saved.v"));
        var missing = await Read("missing-top");
        Check(Status(missing, "build") == "stale" && Data(missing, "ag32").GetProperty("generatedIpBlock").GetString() == "missing",
            "Missing AG32 top file is visible and prevents stale build reuse");
        File.SetLastWriteTimeUtc(PathOf("src/main.c"), DateTime.UtcNow.AddMinutes(1));
        await File.WriteAllTextAsync(PathOf("logic/pins.ve"), ve.Replace("sx_link_enable_0", "tampered"));
        var stale = await Read("stale");
        Check(Status(stale, "build") == "stale" && Status(stale, "memory") == "stale" && Status(stale, "ag32") == "partial" &&
            !Data(stale, "ag32").TryGetProperty("ahb", out _), "Changed input or corrupted interconnect does not reuse old state");
        await File.WriteAllLinesAsync(PathOf("logic/pins.ve"), Enumerable.Range(1, 40).Select(i => $"wire{i} PIN_{i}:INPUT"));
        var wide = Data(await Read("wide"), "ag32");
        Check(wide.GetProperty("pinCountAssigned").GetInt32() == 40 && wide.GetProperty("pins").GetArrayLength() == 32 &&
            wide.GetProperty("truncated").GetBoolean(), "Long lists retain complete counts and explicit truncation");
        await File.WriteAllTextAsync(PathOf("logic/pins.ve"), new string('x', 256 * 1024 + 1));
        var oversized = await Read("oversized");
        Check(Status(oversized, "ag32") == "invalid" && Status(oversized, "device") == "declared",
            "Oversized VE is rejected without losing unrelated device evidence");
        await JsonStore.WriteAsync(PathOf(".studiox/project.json"), manifest with
        {
            DeviceId = "STM32F407ZGT6",
            ToolsetId = "arm.gnu",
            CompilerId = "arm-none-eabi-gcc",
            PinMapping = null,
            Logic = null
        });
        var mismatch = await Read("mismatch");
        Check(Status(mismatch, "device") == "mismatch" && Status(mismatch, "components") == "invalid" &&
            !mismatch.TryGetProperty("ag32", out _), "Cross-family identity mismatch suppresses unrelated pin and memory data");
        var cubeProject = new ProjectManifest(1, "sample", "", "", "", "STM32F407ZGT6", "",
            CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId, ProjectKind.CubeMx,
            new("sample.ioc", "cmake/gcc-arm-none-eabi.cmake", "Debug"));
        await JsonStore.WriteAsync(PathOf(".studiox/project.json"), cubeProject);
        File.Move(PathOf(ProjectBuildSettings.RelativePath), PathOf(".studiox/saved-build.json"));
        async Task WriteLock(ProjectManifest target) => await JsonStore.WriteAsync(PathOf(".studiox/toolchain.lock.json"),
            new ToolchainLock(1, target.ToolsetId, target.ToolsetVersion, fingerprint));
        await WriteLock(cubeProject);
        await File.WriteAllTextAsync(PathOf(".studiox/download.json"), "{DO_NOT_EMIT");
        await File.WriteAllTextAsync(PathOf("sample.ioc"),
            "Mcu.CPN=STM32F407ZGT6\n# DO_NOT_EMIT\nRCC.SYSCLKFreq_VALUE=168000000\nPA5.Signal=GPIO_Output\nPA5.GPIO_Label=DO_NOT_EMIT\n");
        await File.WriteAllTextAsync(PathOf(".build/sample.elf"), "offline image");
        await JsonStore.WriteAsync(PathOf(".build/studiox-build-receipt.json"), receipt with
        {
            project = cubeProject,
            images = [new { relativePath = ".build/sample.elf", format = "elf", sha256 = fingerprint }]
        });
        var cube = await Read("cube");
        Check(Status(cube, "device") == "declared" && Data(cube, "device").GetProperty("flash").GetProperty("bytes").GetInt32() == 1048576 &&
            Status(cube, "build") == "unverified", "CubeMX identity resolves flash independently of damaged download settings");
        Check(Data(cube, "cubeMx").GetProperty("clock").GetProperty("sysHz").GetInt32() == 168000000 &&
            Data(cube, "cubeMx").GetProperty("pins")[0].GetProperty("pin").GetString() == "PA5",
            "CubeMX RCC frequencies and pin signals omit labels and comments");
        stamp = File.GetLastWriteTimeUtc(PathOf("sample.ioc"));
        await File.WriteAllTextAsync(PathOf("sample.ioc"), "Mcu.CPN=STM32F103C8T6\n");
        File.SetLastWriteTimeUtc(PathOf("sample.ioc"), stamp);
        var changed = await Read("cube-changed");
        Check(Status(changed, "device") == "stale" && Status(changed, "cubeMx") == "stale" && Status(changed, "build") == "stale",
            "Regenerated CubeMX identity invalidates the target, pin map and build even with preserved timestamps");
        await JsonStore.WriteAsync(PathOf(".studiox/project.json"), cubeProject with
        {
            DeviceId = "STM32G474RCT6"
        });
        await File.WriteAllTextAsync(PathOf("sample.ioc"), "Mcu.CPN=STM32G474RCT6\n");
        var flash = Data(await Read("cube-banks"), "device").GetProperty("flash");
        Check(flash.GetProperty("layout").GetString() == "dependsOnDbank" && !flash.TryGetProperty("origin", out _),
            "No unverified contiguous address range for switchable STM32 banks");

        var zephyr = ZephyrDeviceCatalog.Profiles.First();
        var target = "studiox_" + zephyr.DeviceId.ToLowerInvariant();
        var zephyrProject = new ProjectManifest(1, "sample", "offline.zephyr", "1.0.0", fingerprint, zephyr.DeviceId,
            ZephyrDeviceCatalog.TemplateId, ZephyrDeviceCatalog.ToolsetId, ZephyrDeviceCatalog.ToolsetVersion, ZephyrDeviceCatalog.CompilerId,
            ProjectKind.Zephyr, EntryFile: "src/main.c", Zephyr: new(2, target, target, "custom", ZephyrDeviceCatalog.ZephyrVersion, false,
                $"boards/others/{target}/{target}.dts"), DevelopmentComponents: [ZephyrDeviceCatalog.Requirement]);
        await JsonStore.WriteAsync(PathOf(".studiox/zephyr-device.json"), device with
        {
            Id = zephyr.DeviceId,
            Architecture = zephyr.Architecture,
            FlashOrigin = zephyr.FlashOrigin,
            FlashBytes = zephyr.FlashBytes,
            RamOrigin = zephyr.RamOrigin,
            RamBytes = zephyr.RamBytes
        });
        await JsonStore.WriteAsync(PathOf(".studiox/project.json"), zephyrProject);
        await WriteLock(zephyrProject);
        var kernel = await Read("zephyr");
        Check(Data(kernel, "device").GetProperty("ram").GetProperty("bytes").GetUInt32() == zephyr.RamBytes &&
            Status(kernel, "build") == "notApplicable", "Zephyr v2 uses the checked device snapshot and ignores foreign build receipts");

        const string images = ".build/arduino/latest/output/";
        Directory.CreateDirectory(PathOf(images));
        await File.WriteAllTextAsync(PathOf("fixture.ino"), "// DO_NOT_EMIT");
        async Task<ArduinoBuildReceipt> Sketch(string id, Dictionary<string, string>? binaries)
        {
            var board = ArduinoBoard.Require(id);
            var platform = board.Platform;
            var sketch = new ProjectManifest(1, "fixture", platform.ToolsetId, platform.CoreVersion, "", board.Fqbn, "arduino-sketch",
                platform.ToolsetId, platform.CoreVersion, platform.CompilerId, ProjectKind.Arduino, EntryFile: "fixture.ino", Arduino: new(id, []));
            await JsonStore.WriteAsync(PathOf(".studiox/project.json"), sketch);
            await WriteLock(sketch);
            await JsonStore.WriteAsync(PathOf(ArduinoDependencyLock.RelativePath), new ArduinoDependencyLock(1, fingerprint, fingerprint));
            var outputName = images + "fixture" + board.FirmwareSuffix;
            await File.WriteAllTextAsync(PathOf(outputName), "offline image");
            var built = new ArduinoBuildReceipt(1, fingerprint, fingerprint, fingerprint, outputName, fingerprint, binaries);
            await JsonStore.WriteAsync(PathOf(ArduinoBuildReceipt.RelativePath), built);
            return built;
        }
        await Sketch("uno", null);
        var avr = await Read("avr");
        Check(avr.GetProperty("project").GetProperty("deviceId").GetString() == "ATmega328P" &&
            Status(avr, "build") == "unverified" && Data(avr, "build").GetProperty("images")[0].GetProperty("format").GetString() == "ihex",
            "Standalone Arduino AVR FQBN resolves the board MCU and Intel HEX");
        var binaries = new Dictionary<string, string>
        {
            ["fixture.ino.bin"] = fingerprint,
            ["fixture.ino.bootloader.bin"] = fingerprint,
            ["fixture.ino.partitions.bin"] = fingerprint
        };
        foreach (var name in binaries.Keys)
        {
            await File.WriteAllTextAsync(PathOf(images + name), "offline image");
        }
        var esp = await Sketch("esp32c3", binaries);
        var esp32 = await Read("esp32");
        Check(Status(esp32, "build") == "unverified" && Data(esp32, "build").GetProperty("imageCount").GetInt32() == 3 &&
            Data(esp32, "build").GetProperty("images").EnumerateArray().All(i => i.GetProperty("format").GetString() == "bin"),
            "ESP32 sketch reports all BIN images");
        File.Move(PathOf(ArduinoDependencyLock.RelativePath), PathOf(".studiox/saved-arduino.lock.json"));
        Check(Status(await Read("esp32-no-lock"), "build") == "stale" && !File.Exists(PathOf(ArduinoDependencyLock.RelativePath)),
            "Missing sketch dependency lock is not recreated");
        File.Move(PathOf(".studiox/saved-arduino.lock.json"), PathOf(ArduinoDependencyLock.RelativePath));
        File.Move(PathOf(images + "fixture.ino.partitions.bin"), PathOf(images + "saved.bin"));
        Check(Status(await Read("esp32-no-table"), "build") == "stale", "A missing ESP32 partition image invalidates the build");
        binaries.Remove("fixture.ino.bootloader.bin");
        await JsonStore.WriteAsync(PathOf(ArduinoBuildReceipt.RelativePath), esp);
        Check(Status(await Read("esp32-bad-receipt"), "build") == "invalid", "An incomplete ESP32 upload manifest is refused");

        var pic = new PicDeviceDefinition("16F877A", 8192, 14, 256, "1.9.176");
        var picProject = new ProjectManifest(1, "sample", "offline.pic", "1.0.0", fingerprint, "PIC16F877A", "blank",
            PicDeviceDefinition.ToolsetId, PicDeviceDefinition.ToolsetVersion, PicDeviceDefinition.CompilerId,
            ProjectKind.Pic, EntryFile: "src/main.c", Pic: pic);
        var picDevice = device with
        {
            Id = picProject.DeviceId,
            Architecture = "pic14",
            FlashOrigin = 0,
            FlashBytes = 14336,
            RamOrigin = 0,
            RamBytes = 368,
            ToolsetId = picProject.ToolsetId,
            ToolsetVersion = picProject.ToolsetVersion,
            CompilerId = picProject.CompilerId,
            Pic = pic,
            LinkerScript = ""
        };
        await JsonStore.WriteAsync(PathOf(".studiox/project.json"), picProject);
        var picPack = pack with
        {
            Id = picProject.PackId,
            Vendor = "Microchip",
            Devices = [picDevice]
        };
        await JsonStore.WriteAsync(PathOf("device/manifest.json"), picPack);
        await WriteLock(picProject);
        Directory.CreateDirectory(PathOf("device/src"));
        Directory.CreateDirectory(PathOf("cmake"));
        Directory.CreateDirectory(PathOf(".build/pic/latest"));
        const string hex = ".build/pic/latest/firmware.hex";
        const string elf = ".build/pic/latest/firmware.elf";
        foreach (var file in new[] { "CMakeLists.txt", "cmake/PicXc8.cmake", "device/src/main.c", "src/main.c", hex, elf })

        {
            await File.WriteAllTextAsync(PathOf(file), "offline");
        }
        await JsonStore.WriteAsync(PathOf(".studiox/pic-build.json"), new
        {
            formatVersion = 2,
            sourceSha256 = fingerprint,
            toolFingerprint = fingerprint,
            buildToolsFingerprint = fingerprint,
            hexRelativePath = hex,
            hexSha256 = fingerprint,
            elfRelativePath = elf,
            elfSha256 = fingerprint
        });
        var xc8 = await Read("pic");
        Check(Status(xc8, "build") == "unverified" && Data(xc8, "build").GetProperty("imageCount").GetInt32() == 2 &&
            Data(xc8, "device").GetProperty("ram").GetProperty("layout").GetString() == "banked" &&
            Data(xc8, "device").GetProperty("programWords").GetInt32() == 8192, "PIC reports both artifacts, program words and banked RAM");
        File.Move(PathOf(elf), PathOf(".build/pic/latest/saved.elf"));
        Check(Status(await Read("pic-no-symbols"), "build") == "stale", "Missing PIC ELF invalidates evidence even with a present HEX");
        try
        {
            using (var oversizedPack = File.Create(PathOf("device/manifest.json")))
            {
                oversizedPack.SetLength(32 * 1024 * 1024 + 1);
            }
            Check((await Read("pic-oversized")).GetProperty("code").GetString() == "PROJECT_PIC",
                "Oversized PIC manifest is rejected before parsing without returning local paths");
        }
        finally
        {
            await JsonStore.WriteAsync(PathOf("device/manifest.json"), picPack);
        }
        await JsonStore.WriteAsync(Path.Combine(output, "result.json"), new
        {
            success = true,
            checks,
            hardware = false
        });
    }
}
