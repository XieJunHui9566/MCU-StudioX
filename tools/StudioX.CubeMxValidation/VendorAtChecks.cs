using System.Xml.Linq;
using StudioX.Engine;
using StudioX.Foundation;

internal static class VendorAtChecks
{
    // 已知碰撞对的模拟器件读数，独立于产品目录，板卡识别不访问调试探针。
    private static readonly (string Device, uint Pid, int Series, uint FlashKiB, uint RamKiB)[] Shared =
    [
        ("AT32F413KBU7-4", 0x700301c5, 0x04, 128, 32), ("AT32F415CBT7", 0x700301c5, 0x05, 128, 32),
        ("AT32F413RCT7", 0x70030240, 0x04, 256, 32), ("AT32F415RCT7", 0x70030240, 0x05, 256, 32),
        ("AT32F413CCT7", 0x70030242, 0x04, 256, 32), ("AT32F415KCU7-4", 0x70030242, 0x05, 256, 32),
        ("AT32A423VCT7", 0x700a3240, 0x1d, 256, 48), ("AT32F423VCT7", 0x700a3240, 0x12, 256, 48),
        ("AT32A423K8U7-4", 0x70032115, 0x1d, 64, 32), ("AT32F423K8U7-4", 0x70032115, 0x12, 64, 32),
        ("AT32F403ACCT7", 0x70050242, 0x07, 256, 96)
    ];

    internal static string CheckIdentity(string id)
    {
        var part = Shared.SingleOrDefault(p => p.Device.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (part.Device == null)
        {
            return "";
        }
        var peer = Shared.SingleOrDefault(p => p.Pid == part.Pid && p.Device != part.Device);
        var mvfr = part.Series is 4 or 5
            ? $"set fp {(part.Series == 4 ? 0 : 0x10110021)}; reject MVFR0; set fp {(part.Series == 4 ? 0x10110021 : 0)}"
            : "";
        return FormattableString.Invariant($$"""
            proc studiox_read {addr} {
                if {$addr == 0xe000ed00} {return 0x410fc241}
                if {$addr == 0xe0042000} {return 0x{{part.Pid:x8}}}
                if {$addr == 0x1ffff7f0} {return $::series}
                if {$addr == 0xe000ef40} {return $::fp}
                error "unexpected read"
            }
            proc studiox_flash_bank {} {return [list base 0x08000000 size {{part.FlashKiB * 1024}}]}
            proc reject {field} {
                if {![catch {studiox_check_target} msg] || [string first $field $msg] == -1} {error "Missing $field rejection: $msg"}
            }
            set series 0x{{peer.Series:x2}}000000
            reject UID_SERIES
            set series 0x{{part.Series:x2}}345678
            {{mvfr}}
            studiox_check_target
            """);
    }

    // 读取用户本机 Work Bench 模板和原配的 GCC 启动文件、链接脚本。仅在新目录生成最小测试输入。
    public static async Task<int> RunAsync(string runtime, string output, string templates)
    {
        output = Path.GetFullPath(output);
        if (Path.Exists(output))
        {
            throw new InvalidOperationException("Choose a new validation directory.");
        }
        templates = Path.GetFullPath(templates);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"));
        var inspector = new ProjectDirectoryInspector(new CubeMxImportService(catalog));
        var fixtures = new List<string>();
        foreach (var (family, device, mode) in new[]
        {
            ("AT32F011", "AT32F011C8T7", "CMake"),
            ("AT32F413", "AT32F413RCT7", "CMake"),
            ("AT32F415", "AT32F415RCT7", "CMake"),
            ("AT32A423", "AT32A423VCT7", "CMake"),
            ("AT32F421", "AT32F421C8T7", "MDK_V5"),
            ("AT32F423", "AT32F423VCT7", "Makefile")
        })
        {
            var root = Path.Combine(output, family);
            fixtures.Add(root);
            var template = Path.Combine(templates, family);
            var linker = family + "x" + device[^3] + "_FLASH.ld";
            var startup = $"startup_{family.ToLowerInvariant()}.s";
            var cpu = family == "AT32F011" ? "cm0plus" : "cm4";
            void Write(string path, string text)
            {
                var file = PathBoundary.Resolve(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, text);
            }
            Directory.CreateDirectory(root);
            Write("example.ATWP", $"<Root><MCUInfo><MCUName>{device}</MCUName></MCUInfo></Root>");
            var gcc = mode == "MDK_V5" ? "GCC/" : "";
            foreach (var name in new[] { linker, startup })

            {
                Write(gcc + name, await File.ReadAllTextAsync(Path.Combine(template, "Eclipse_gcc", name)));
            }
            foreach (var directory in new[] { "project/inc", "libraries/drivers/inc", $"libraries/cmsis/{cpu}/core_support" })

            {
                Write(directory + "/test.h", "");
            }
            Write("project/src/main.c", $"#ifndef {device}\n#error wrong device\n#endif\nint main(void) {{\n    while (1) {{ __asm volatile (\"nop\"); }}\n}}");
            Write($"libraries/cmsis/{cpu}/device_support/system_{family.ToLowerInvariant()}.c", "void SystemInit(void) {}");
            foreach (var name in new[] { "syscalls", "sysmem", family.ToLowerInvariant() + "_wk_config", family.ToLowerInvariant() + "_int" })

            {
                Write("project/src/" + name + ".c", "");
            }

            if (mode == "MDK_V5")
            {
                var mdk = XDocument.Load(Path.Combine(template, mode, "template.uvprojx"));
                mdk.Descendants("File").Where(file => file.Element("FilePath")?.Value.Contains(@"\drivers\src\") == true).Remove();
                Write("project/MDK_V5/example.uvprojx", mdk.ToString());
            }
            else
            {
                string[] files = mode == "Makefile" ? ["Makefile"] :
                    ["CMakeLists.txt", "cmake/at32_workbench/CMakeLists.txt", "cmake/gcc-arm-none-eabi.cmake"];
                foreach (var file in files)
                {
                    var text = await File.ReadAllTextAsync(Path.Combine(template, mode, file));
                    Write(file, text.Replace("MCU_NAME", device).Replace("AT32Fxxxxx_FLASH.ld", linker)
                        .Replace("AT32xxxx_FLASH.ld", linker));
                }
            }

            if (mode == "Makefile")
            {
                var content = await File.ReadAllTextAsync(Path.Combine(root, mode));
                async Task Reject(string text, string code)
                {
                    Write(mode, text);
                    try
                    {
                        var vendor = (await inspector.InspectAsync(root)).Vendor!;
                        await VendorProjectService.PreviewAsync(root, vendor);
                    }
                    catch (StudioXException ex) when (ex.Code == code)
                    {
                        return;
                    }
                    throw new InvalidOperationException($"Expected {code} while checking AT32 Makefile.");
                }
                await Reject(content + "\ninclude other.mk", "VENDOR_LAYOUT");
                await Reject(content.Replace("project/src/main.c", "$(shell echo main.c)"), "VENDOR_LAYOUT");
                await Reject(content.Replace("project/src/main.c", "project/src/main.c other/main.c"), "VENDOR_LAYOUT");
                await Reject(content.Replace("project/src/main.c", "../external.c"), "VENDOR_LAYOUT");
                await Reject(content.Replace("-D" + device, "-D" + device + " -DAT32F423RCT7=1"), "VENDOR_CONFLICT");
                Write("project/MDK_V5/stale.uvprojx", "<Project/>");
                await Reject(content, "VENDOR_LAYOUT");
                File.Delete(Path.Combine(root, "project/MDK_V5/stale.uvprojx"));
                Console.WriteLine("PASS AT32 Makefile rules, dynamic input, object collision, boundary, device and competing export guards.");
            }
        }
        var builds = Path.Combine(output, "builds");
        var result = await VendorBuildChecks.RunAsync(runtime, builds, [.. fixtures]);
        if (result != 0)
        {
            return result;
        }
        var data = Path.Combine(builds, "data");
        var tested = new HashSet<string>();
        foreach (var directory in Directory.EnumerateDirectories(builds))
        {
            if (!File.Exists(Path.Combine(directory, ".studiox", "project.json")))
            {
                continue;
            }
            var part = await ProjectService.ReadAsync(directory);
            if (!Shared.Any(p => p.Device == part.DeviceId))
            {
                continue;
            }
            result = await VendorHardwareChecks.RunAsync(runtime, data, directory);
            if (result != 0)
            {
                return result;
            }
            tested.Add(part.DeviceId);
        }
        if (!tested.SetEquals(["AT32F413RCT7", "AT32F415RCT7", "AT32A423VCT7", "AT32F423VCT7"]))

        {
            throw new InvalidOperationException("Missing imported shared-PID fixture.");
        }
        var tools = await catalog.ResolveAsync(CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId);
        foreach (var part in Shared)
        {
            if (tested.Contains(part.Device))
            {
                continue;
            }
            var project = new ProjectManifest(1, "test", "", "", "", part.Device,
                "", CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId,
                ProjectKind.Vendor, Vendor: new("test.ATWP", "AT32 Work Bench"));
            var plan = new VendorBuildPlan("main.c", "firmware.ld", [], [], [], ["-mcpu=cortex-m4", "-mthumb"],
                0x08000000, part.FlashKiB * 1024, 0x20000000, part.RamKiB * 1024);
            var config = VendorHardware.Resolve(project, plan, data);
            await VendorHardwareChecks.VerifyAsync(data, config, tools, "firmware.elf",
                OpenOcdService.CreateArguments(data, config, config.Options, tools, "firmware.elf", "elf"));
        }
        return 0;
    }
}
