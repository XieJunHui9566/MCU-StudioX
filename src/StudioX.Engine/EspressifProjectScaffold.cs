namespace StudioX.Engine;

using StudioX.Foundation;
using StudioX.Packages;

/// <summary>生成原生 IDF 工程入口，SDK 源码和开发环境组件不复制到每个工程。</summary>
internal static class EspressifProjectScaffold
{
    public static void Validate(ProjectManifest project)
    {
        if (EspressifPackProfile.IsRetiredToolset(project.ToolsetId) || EspressifPackProfile.IsRetiredPack(project.PackId) ||
            project.Espressif is { Target: "esp8266" } or { Framework: "esp8266-rtos-sdk" })
        {
            throw new StudioXException("PROJECT_ESPRESSIF_RETIRED", "当前版本已移除 ESP8266 支持。工程文件已保留，请使用支持该目标的旧版环境打开。");
        }
        if (project.Espressif is not { } settings)
        {
            if (project.ToolsetId == "espressif.idf")
            {
                throw new StudioXException("PROJECT_ESPRESSIF_SETTINGS", "Espressif 开发环境组件必须有明确的 SDK 与构建目标配置。");
            }
            return;
        }
        EspressifPackProfile.ValidateFramework(new EspressifDeviceDefinition(settings.Framework, settings.Target, settings.SdkVersion));
        if (settings.FormatVersion != 1 || project.Kind != ProjectKind.Pack || project.CubeMx is not null || project.Logic is not null ||
            project.ToolsetId != EspressifPackProfile.ToolsetId(settings.Framework) ||
            project.CompilerId != EspressifPackProfile.CompilerId(settings.Framework))
        {
            throw new StudioXException("PROJECT_ESPRESSIF_SETTINGS", "Espressif 工程类型、SDK 与工具锁定信息不一致。");
        }
    }

    public static async Task WriteAsync(string directory, BuildPlan plan, CancellationToken token)
    {
        var settings = plan.Project.Espressif!;
        var template = plan.Device.Templates.Single(template => template.Id == plan.Project.TemplateId);
        if (template.EspressifExample is not null)
        {
            await EspressifExampleScaffold.WriteAsync(directory, plan, template, token);
            return;
        }
        var componentPath = Path.Combine(directory, "src", "CMakeLists.txt");
        if (File.Exists(componentPath))
        {
            throw new StudioXException("PROJECT_RESERVED_FILE", "器件包占用了 Espressif 应用组件的生成入口：src/CMakeLists.txt");
        }
        var targetLine = $"set(IDF_TARGET \"{settings.Target}\" CACHE STRING \"StudioX locked SDK target\")\n";
        var root = "# 用户维护：添加组件时使用 EXTRA_COMPONENT_DIRS；SDK 与工具路径由 IDE 提供。\n" +
            "cmake_minimum_required(VERSION 3.16)\n\n" + targetLine +
            "set(EXTRA_COMPONENT_DIRS \"${CMAKE_CURRENT_LIST_DIR}/src\")\n" +
            "set(COMPONENTS src)\n" +
            "include($ENV{IDF_PATH}/tools/cmake/project.cmake)\n" +
            $"project({ProjectName.BuildIdentifier(plan.Project.Name)})\n";
        await File.WriteAllTextAsync(Path.Combine(directory, "CMakeLists.txt"), root, token);
        var component = "# 用户维护：新增源文件或组件依赖时在这里声明，避免全目录递归收集。\n" +
            "idf_component_register(SRCS \"main.c\"\n" +
            "    INCLUDE_DIRS \".\" \"../include\"\n" +
            "    PRIV_REQUIRES freertos esp_system)\n";
        await File.WriteAllTextAsync(componentPath, component, token);
        var defaults = $"CONFIG_IDF_TARGET=\"{settings.Target}\"\n";
        if (plan.Device.Id == "ESP32-WROOM-32")
        {
            // 只有已核验的具体模块容量可以成为默认配置；通用 SoC 目标由用户核对板级 Flash。
            defaults += "CONFIG_ESPTOOLPY_FLASHSIZE_4MB=y\n";
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "sdkconfig.defaults"), defaults, token);
    }
}
