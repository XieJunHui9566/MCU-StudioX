namespace StudioX.Packages;

using StudioX.Foundation;

/// <summary>约束已接入的 SDK 和目标，防止器件包把其他架构误送入 IDF 构建流程。</summary>
public static class EspressifPackProfile
{
    // 旧版本的器件包和工具目录可能仍在磁盘或已签名的远程索引中。只识别原生 SDK 身份。
    public static bool IsRetiredPack(string? id) =>
        string.Equals(id, "espressif.esp8266", StringComparison.OrdinalIgnoreCase);

    public static bool IsRetiredToolset(string? id) =>
        string.Equals(id, "espressif.esp8266-rtos", StringComparison.OrdinalIgnoreCase);

    private static bool IsRetiredSdk(EspressifDeviceDefinition? profile) =>
        string.Equals(profile?.Target, "esp8266", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(profile?.Framework, "esp8266-rtos-sdk", StringComparison.OrdinalIgnoreCase);

    internal static bool IsRetired(PackManifest manifest) => IsRetiredPack(manifest.Id) ||
        manifest.Devices.Any(device => IsRetiredSdk(device?.Espressif) || IsRetiredToolset(device?.ToolsetId));

    internal static StudioXException Retired() =>
        new("PACK_ESPRESSIF_RETIRED", "此版本已不再支持 ESP8266 原生 SDK 工程和器件包。");

    public static void ValidateFramework(EspressifDeviceDefinition profile)
    {
        if (IsRetiredSdk(profile))
        {
            throw Retired();
        }
        // 原生契约按 5.x/6.x 分开验收；接受精确发行身份，不把未知主版本交给已有适配器。
        if (profile.Framework != "esp-idf" || profile.SdkVersion is null ||
            !System.Text.RegularExpressions.Regex.IsMatch(profile.SdkVersion, @"\A[56]\.[0-9]+\.[0-9]+\z") ||
            profile.Target is not ("esp32" or "esp32p4" or "esp32s3" or "esp32c3" or "esp32c5" or "esp32c6"))
        {
            throw new StudioXException("PACK_ESPRESSIF_SDK", "不支持此 SDK 版本或构建目标。请指定 ESP-IDF 5.x 或 6.x 的完整发行版本和受支持的 ESP32 系列目标。");
        }
    }

    public static string ToolsetId(string framework) => framework == "esp-idf"
        ? "espressif.idf" : throw new StudioXException("PACK_ESPRESSIF_SDK", "仅支持 ESP-IDF 开发环境组件。");

    public static string CompilerId(string framework) => framework == "esp-idf"
        ? "esp-idf" : throw new StudioXException("PACK_ESPRESSIF_SDK", "仅支持 ESP-IDF 编译器。");

    public static void Validate(DeviceDefinition device)
    {
        var profile = device.Espressif ??
            throw new StudioXException("PACK_ESPRESSIF_SDK", "Espressif 器件缺少明确的 SDK 与构建目标配置。");
        ValidateFramework(profile);
        var architecture = profile.Target is "esp32" or "esp32s3" ? "xtensa" : "riscv";
        if (device.Architecture != architecture || device.ToolsetId != ToolsetId(profile.Framework) ||
            device.CompilerId != CompilerId(profile.Framework))
        {
            throw new StudioXException("PACK_ESPRESSIF_TOOLSET", "Espressif 架构、SDK 与工具锁定信息不一致。");
        }
        // SDK 拥有启动、链接、CPU 参数和 Flash 分区；不能静默忽略包里额外声明的裸机构建参数。
        if (device.LinkerScript != "" || device.OpenOcd is not null ||
            device.CpuFlags is not { Count: 0 } || device.Defines is not { Count: 0 } ||
            device.IncludeDirectories is not { Count: 0 } || device.Sources is not { Count: 0 } ||
            device.CompileOptions is not { Count: 0 } || device.LinkOptions is not { Count: 0 } ||
            device.Templates is null || device.Templates.Any(template => template.Build is not null ||
                template.Files?.ContainsKey("src/CMakeLists.txt") == true))
        {
            throw new StudioXException("PACK_ESPRESSIF_BUILD", "Espressif 包必须使用原生 SDK 组件，不能混用裸机链接脚本、构建参数或探针配置。");
        }
        foreach (var template in device.Templates)
        {
            if (template.EspressifExample is { } example &&
                (template.Files is not null ||
                string.IsNullOrWhiteSpace(example.ExampleDirectory) ||
                !example.ExampleDirectory.StartsWith("templates/", StringComparison.Ordinal) ||
                !template.EntryFile.StartsWith(example.ExampleDirectory.TrimEnd('/') + "/main/", StringComparison.Ordinal)))
            {
                throw new StudioXException("PACK_ESPRESSIF_EXAMPLE", "原生 IDF 示例必须保留包内 main 组件布局，不能混用普通模板文件映射。");
            }
        }
    }
}
