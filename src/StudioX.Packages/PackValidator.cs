namespace StudioX.Packages;

using System.Security.Cryptography;
using System.Text.RegularExpressions;
using StudioX.Foundation;

public static partial class PackValidator
{
    public static void Validate(PackManifest manifest, string root)
    {
        if (manifest.FormatVersion != 1)
        {
            throw new StudioXException("PACK_FORMAT", "需要 StudioX Pack 格式 1；旧产品芯片包不能直接导入。");
        }
        Token(manifest.Id);
        Version(manifest.Version);
        if (string.IsNullOrWhiteSpace(manifest.DisplayName) || string.IsNullOrWhiteSpace(manifest.Vendor) || manifest.Devices is not { Count: > 0 })
        {
            throw new StudioXException("PACK_MANIFEST", "芯片包缺少名称、厂商或器件。");
        }
        if (EspressifPackProfile.IsRetired(manifest))
        {
            throw EspressifPackProfile.Retired();
        }
        var devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in manifest.Devices)
        {
            Token(device.Id);
            Token(device.ToolsetId);
            Version(device.ToolsetVersion);
            if (!devices.Add(device.Id))
            {
                throw new StudioXException("PACK_DUPLICATE_DEVICE", "芯片型号重复。");
            }
            if (device.Espressif is not null)
            {
                EspressifPackProfile.Validate(device);
            }
            if ((device.Espressif is null && (device.Architecture is not ("arm" or "riscv" or "mcs51" or "mcs251" or "avr" or "pic12" or "pic14") || device.FlashBytes == 0 || device.RamBytes == 0)) ||
                (ulong)device.FlashOrigin + device.FlashBytes > 0x100000000UL || (ulong)device.RamOrigin + device.RamBytes > 0x100000000UL)
            {
                throw new StudioXException("PACK_DEVICE", "芯片架构或内存定义无效。");
            }
            if (device.Architecture is "pic12" or "pic14" || device.Pic is not null)
            {
                PicDeviceDefinition.Validate(device);
            }
            if (device.Architecture == "avr" && (device.Id != "ATmega328P" || device.ToolsetId != "arduino.avr" ||
                device.ToolsetVersion != "1.8.8" || device.CompilerId != "avr-gcc-7.3.0-arduino7" ||
                device.FlashOrigin != 0 || device.FlashBytes != 32768 || device.RamOrigin != 256 || device.RamBytes != 2048 || device.LinkerScript != "" ||
                device.OpenOcd is not null || device.Espressif is not null || device.Templates is not { Count: 1 } || device.Templates[0].Id != "arduino-sketch"))
            {
                throw new StudioXException("PACK_AVR", "首批 AVR 器件只接受已核实的 ATmega328P Arduino 配置；链接由官方核心负责。");
            }
            if (device.Architecture == "mcs51" && (device.ToolsetId != "stc.sdcc" || device.CompilerId != "sdcc-4.5.0-15242" ||
                device.LinkerScript != "" || device.OpenOcd is not null))
            {
                throw new StudioXException("PACK_DEVICE", "MCS-51 器件需要 STC SDCC 开发环境组件，不使用 OpenOCD 或 GCC 链接脚本。");
            }
            // 新 SDK 的目标与内容由 SDK 契约校验；旧 R89 仍保持原有身份与内存边界。
            var mx251Sdk = device.CompilerId is not null && Mx251SdkCompiler().IsMatch(device.CompilerId);
            if (device.Architecture == "mcs251" && (device.ToolsetId != "studiox.mx251" ||
                (!mx251Sdk && (device.Id != "AI8051U-34K64" || device.CompilerId != "mx251-r89" ||
                    device.ToolsetVersion != "0.1.89" || device.FlashOrigin != 0xff0000 || device.FlashBytes != 65536 ||
                    device.RamOrigin != 0x10000 || device.RamBytes != 32768)) ||
                device.LinkerScript != "" || device.OpenOcd is not null || device.Espressif is not null || device.Pic is not null ||
                device.CpuFlags is not { Count: 0 } || device.CompileOptions is not { Count: 0 } || device.LinkOptions is not { Count: 0 }))
            {
                throw new StudioXException("PACK_MCS251", "MCS-251 需要明确的 MX251 SDK 或历史 R89 身份；目标、内存与构建选项由匹配的 SDK profile 核对。");
            }
            if (string.IsNullOrWhiteSpace(device.CompilerId) || device.CpuFlags is null || device.Defines is null ||
                device.Sources is null || device.IncludeDirectories is null || device.CompileOptions is null || device.LinkOptions is null)
            {
                throw new StudioXException("PACK_BUILD", "器件构建信息不完整。");
            }
            foreach (var flag in device.CpuFlags.Concat(device.Defines).Concat(device.CompileOptions).Concat(device.LinkOptions))
            {
                if (string.IsNullOrEmpty(flag) || flag.Any(c => c is '\n' or '\r' or '\0' or ';' or '$' or '"' or '\\'))
                {
                    throw new StudioXException("PACK_BUILD_VALUE", "构建参数包含不支持的字符。");
                }
            }
            if (device.Architecture is not ("mcs51" or "mcs251" or "avr" or "pic12" or "pic14") && device.Espressif is null)
            {
                RequireFile(root, device.LinkerScript);
            }
            foreach (var source in device.Sources)
            {
                RequireFile(root, source);
            }
            foreach (var include in device.IncludeDirectories)
            {
                if (!Directory.Exists(PathBoundary.Resolve(root, include)))
                {
                    throw new StudioXException("PACK_INCLUDE", $"包含目录不存在：{include}");
                }
            }
            if (device.MonitorFirmware is { } monitor)
            {
                ValidateMonitorFirmware(monitor, root);
            }
            var templates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (device.Templates is not { Count: > 0 })
            {
                throw new StudioXException("PACK_TEMPLATE", "器件没有工程模板。");
            }
            foreach (var template in device.Templates)
            {
                _ = DevelopmentComponentRequirements.ForTemplate(device, template);
                Token(template.Id);
                if (!templates.Add(template.Id))
                {
                    throw new StudioXException("PACK_TEMPLATE", "模板 ID 重复。");
                }
                RequireFile(root, template.EntryFile);
                if (device.Architecture == "mcs251" || template.Mx251Configuration is not null)
                {
                    if (device.Architecture != "mcs251" || template.Mx251Configuration is null || template.Build is not null ||
                        template.MicroPython is not null || template.EspressifExample is not null || template.Ag32Sources is not null ||
                        template.GraphicalConfiguration is not null)
                    {
                        throw new StudioXException("PACK_MCS251_TEMPLATE", "MCS-251 模板需要独立构建配置，不能混用其它构建框架。");
                    }
                    RequireFile(root, template.Mx251Configuration);
                }
                if (template.GraphicalConfiguration is { } graphical)
                {
                    RequireFile(root, graphical.File);
                    _ = GraphicalConfigurationFile.ReadTemplate(root, graphical.File, device.Id);
                    if (template.MicroPython is not null || template.EspressifExample is not null || device.Pic is not null)
                    {
                        throw new StudioXException("MCUCONFIG_TEMPLATE", "当前配置模板仅支持原生 C/C++ 器件工程。");
                    }
                }
                if (template.Ag32Sources is not null && (manifest.Vendor != "AGM" || device.Architecture != "riscv" ||
                    device.ToolsetId != "agm.agrv" || template.MicroPython is not null || template.EspressifExample is not null))
                {
                    throw new StudioXException("PACK_AG32_TEMPLATE", "AG32 模式模板需要 AGM RISC-V 器件配置。");
                }
                if (template.Ag32Sources is { } ag32Sources)
                {
                    RequireFile(root, ag32Sources.PinMapFile);
                    RequireFile(root, ag32Sources.VerilogFile);
                    if (ag32Sources.EntryFile is { } entryFile)
                    {
                        RequireFile(root, entryFile);
                    }
                }
                foreach (var replaced in template.ReplacesTemplates ?? [])
                {
                    Token(replaced);
                    if (device.Templates.Any(item => item.Id.Equals(replaced, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new StudioXException("PACK_TEMPLATE", "被合并的旧模板不能同时作为当前模板提供。");
                    }
                }
                if (template.MicroPython is { } microPython)
                {
                    microPython.Validate(device.Id);
                    if (device.Architecture != "arm" || template.Build is not null || template.EspressifExample is not null ||
                        device.Espressif is not null || !template.EntryFile.EndsWith(".py", StringComparison.Ordinal))
                    {
                        throw new StudioXException("PACK_MICROPYTHON", "MicroPython 模板不能包含 C 构建覆盖或其他 SDK 模式。");
                    }
                }
                if (template.EspressifExample is { } example)
                {
                    if (device.Espressif is null)
                    {
                        throw new StudioXException("PACK_ESPRESSIF_EXAMPLE", "原生 IDF 示例需要明确的 Espressif 设备配置。");
                    }
                    RequireFile(root, example.ExampleDirectory + "/CMakeLists.txt");
                    RequireFile(root, example.ExampleDirectory + "/main/CMakeLists.txt");
                    RequireFile(root, example.ExampleDirectory + "/LICENSE");
                    RequireFile(root, example.ExampleDirectory + "/template-source.json");
                }
                foreach (var build in new[] { template.Build, template.Ag32Sources?.Build }.OfType<TemplateBuild>())
                {
                    if (build.Defines is null || build.IncludeDirectories is null || build.Sources is null || build.CompileOptions is null || build.LinkOptions is null)
                    {
                        throw new StudioXException("PACK_TEMPLATE", "模板构建信息不完整。");
                    }
                    foreach (var flag in build.Defines.Concat(build.CompileOptions).Concat(build.LinkOptions))
                    {
                        if (string.IsNullOrEmpty(flag) || flag.Any(c => c is '\n' or '\r' or '\0' or ';' or '$' or '"' or '\\'))
                        {
                            throw new StudioXException("PACK_BUILD_VALUE", "模板构建参数包含不支持的字符。");
                        }
                    }
                    foreach (var source in build.Sources)
                    {
                        RequireFile(root, source);
                    }
                    foreach (var include in build.IncludeDirectories)
                    {
                        if (!Directory.Exists(PathBoundary.Resolve(root, include)))
                        {
                            throw new StudioXException("PACK_INCLUDE", "模板包含目录不存在：" + include);
                        }
                    }
                }
                if (template.Files is not null)
                {
                    var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { template.MicroPython is null ? "src/main.c" : "main.py" };
                    foreach (var (destination, source) in template.Files)
                    {
                        _ = PathBoundary.Resolve(root, destination);
                        var allowed = template.MicroPython is not null
                            ? destination is "boot.py" or "README.md" || destination.StartsWith("lib/", StringComparison.Ordinal) && destination.EndsWith(".py", StringComparison.Ordinal)
                            : destination.StartsWith("src/", StringComparison.Ordinal) || destination.StartsWith("include/", StringComparison.Ordinal);
                        if (!allowed || !destinations.Add(destination))
                        {
                            throw new StudioXException("PACK_TEMPLATE_FILE", template.MicroPython is null
                                ? "模板用户文件必须放在 src/ 或 include/ 中，且不能重名。"
                                : "MicroPython 附加文件只允许 boot.py、README.md 或 lib/ 下的 .py 文件，且不能重名。");
                        }
                        RequireFile(root, source);
                    }
                }
            }
            if (device.OpenOcd is { } openOcd)
            {
                if (openOcd.ApplicationFlashBytes is { } size && (size == 0 || size > device.FlashBytes))
                {
                    throw new StudioXException("PACK_FLASH", "应用 Flash 范围必须大于零且不超过器件物理容量。");
                }
                RequireFile(root, openOcd.TargetScript);
                if (openOcd.Probes is not { Count: > 0 })
                {
                    throw new StudioXException("PACK_PROBE", "缺少烧录器配置。");
                }
                var probes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var probe in openOcd.Probes)
                {
                    Token(probe.Id);
                    _ = PathBoundary.Resolve(root, probe.InterfaceScript);
                    if (!probes.Add(probe.Id) || !probe.InterfaceScript.StartsWith("interface/", StringComparison.Ordinal) ||
                        probe.Transport is not ("swd" or "jtag" or "hla_swd" or "dapdirect_swd" or "sdi") || probe.DefaultSpeedKhz is < 100 or > 15000)
                    {
                        throw new StudioXException("PACK_PROBE", "烧录器标识、接口、传输方式或默认速度无效。");
                    }
                    if (probe.Transport == "sdi")
                    {
                        if (device.Architecture != "riscv" || device.ToolsetId != "wch.riscv" || probe.Id != "wch-link" || probe.DefaultSpeedKhz is not (400 or 4000 or 6000))
                        {
                            throw new StudioXException("PACK_PROBE", "SDI 配置需要 WCH RISC-V 开发环境组件和有效的 WCH-Link 速度。");
                        }
                        RequireFile(root, probe.InterfaceScript);
                    }
                }
            }
        }
    }

    private static void ValidateMonitorFirmware(MonitorFirmwareDefinition monitor, string root)
    {
        Token(monitor.Id);
        Token(monitor.Protocol);
        Version(monitor.Version);
        if (string.IsNullOrWhiteSpace(monitor.DisplayName) || string.IsNullOrWhiteSpace(monitor.BootloaderVersion) ||
            monitor.BootloaderStatus is < 0 or > 255 || monitor.ImageBytes is < 1 or > 67108864 ||
            monitor.ImageSha256 is not { Length: 64 } || !monitor.ImageSha256.All(Uri.IsHexDigit))
        {
            throw new StudioXException("PACK_MONITOR", "监控固件名称、适用引导程序、长度或 SHA-256 无效。");
        }
        RequireFile(root, monitor.ImageFile);
        RequireFile(root, monitor.ProvenanceFile);
        var image = PathBoundary.Resolve(root, monitor.ImageFile);
        using var stream = File.OpenRead(image);
        if (stream.Length != monitor.ImageBytes ||
            !Convert.ToHexString(SHA256.HashData(stream)).Equals(monitor.ImageSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StudioXException("PACK_MONITOR_HASH", "监控固件与器件包声明的长度或 SHA-256 不符。");
        }
    }

    public static void Token(string? value)
    {
        if (value is null || !SafeToken().IsMatch(value))
        {
            throw new StudioXException("ID_INVALID", $"标识符无效：{value}");
        }
    }
    public static void Version(string? value)
    {
        if (value is null || !ExactVersion().IsMatch(value))
        {
            throw new StudioXException("VERSION_INVALID", "版本必须是明确的 major.minor.patch。");
        }
    }
    private static void RequireFile(string root, string path)
    {
        if (!File.Exists(PathBoundary.Resolve(root, path)))
        {
            throw new StudioXException("PACK_FILE_MISSING", $"芯片包缺少文件：{path}");
        }
    }
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$", RegexOptions.CultureInvariant)] private static partial Regex SafeToken();
    [GeneratedRegex(@"^mx251-v[0-9]+\.[0-9]{4}(?:LST)?$", RegexOptions.CultureInvariant)] private static partial Regex Mx251SdkCompiler();
    [GeneratedRegex("^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)$", RegexOptions.CultureInvariant)] private static partial Regex ExactVersion();
}
