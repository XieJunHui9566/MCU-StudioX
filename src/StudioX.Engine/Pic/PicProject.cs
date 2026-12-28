namespace StudioX.Engine.Pic;

using StudioX.Foundation;
using StudioX.Packages;

/// <summary>校验 PIC 器件、CMake 入口和工具身份；不能混用通用 GCC 配置。</summary>
public static class PicProject
{
    public static async Task ValidateAsync(string root, ProjectManifest project, CancellationToken token)
    {
        if (project.Kind != ProjectKind.Pic || project.Pic is null || project.Arduino is not null || project.CubeMx is not null ||
            project.Espressif is not null || project.MicroPython is not null || project.Zephyr is not null || project.Logic is not null || project.PinMapping is not null)
        {
            throw new StudioXException("PROJECT_PIC", "PIC 工程身份或模式配置无效。");
        }
        ProjectName.Validate(project.Name);
        // 工程检查先于组件解析，必须在首次解析器件包时执行相同的大小限制。
        var pack = await JsonStore.ReadBoundedAsync<PackManifest>(PathBoundary.Resolve(root, "device/manifest.json"),
            32 * 1024 * 1024, "PROJECT_PIC", token);
        if (pack.Devices == null || pack.Devices.Any(item => item?.Templates == null || item.Templates.Any(template => template == null)))

        {
            throw new StudioXException("PROJECT_PIC", "PIC 器件或模板清单不完整。");
        }
        var device = pack.Devices.SingleOrDefault(item => item.Id == project.DeviceId);
        if (pack.FormatVersion != 1 || pack.Id != project.PackId || pack.Version != project.PackVersion || device is null ||
            project.Pic != device.Pic || project.ToolsetId != device.ToolsetId || project.ToolsetVersion != device.ToolsetVersion ||
            project.CompilerId != device.CompilerId || !device.Templates.Any(item => item.Id == project.TemplateId))
        {
            throw new StudioXException("PROJECT_PIC", "PIC 工程与器件包的型号、模板或工具版本不一致。");
        }
        PackValidator.Validate(pack, PathBoundary.Resolve(root, "device"));
        if (!File.Exists(PathBoundary.Resolve(root, "CMakeLists.txt")) || !File.Exists(PathBoundary.Resolve(root, "cmake/PicXc8.cmake")))
        {
            throw new StudioXException("PIC_CMAKE_REQUIRED", "旧版直接 XC8 工程已停止兼容。请创建 CMake + Ninja PIC 工程后导入源码、头文件及配置位。");
        }
        if (File.Exists(PathBoundary.Resolve(root, ProjectBuildSettings.RelativePath)))
        {
            throw new StudioXException("PIC_BUILD_SETTINGS", "PIC 的编译参数在 CMake 目标中维护；不接受 .studiox/build.json 中的 GCC 专用设置。");
        }
    }

    internal static void ValidateTools(ResolvedToolset tools)
    {
        if (tools.Manifest.Purpose != "pic-xc8" || tools.Manifest.ComponentVersions?.GetValueOrDefault("xc8") != "4.00" ||
            tools.Manifest.ComponentVersions?.GetValueOrDefault("PIC16Fxxx_DFP") != "1.9.176")
        {
            throw new StudioXException("PIC_TOOLS", "需要锁定的 XC8 4.00 与 PIC16Fxxx DFP 1.9.176 独立组件。");
        }
        _ = tools.ResourceDirectory("pic-dfp");
        _ = tools.ResourceDirectory("pic-headers");
    }
}
