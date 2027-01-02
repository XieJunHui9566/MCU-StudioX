namespace StudioX.Engine;

using StudioX.Foundation;

/// <summary>用户主动打开一个目录时先识别来源。此阶段不保存清单、不运行厂商构建脚本。</summary>
public sealed class ProjectDirectoryInspector(CubeMxImportService cubeMx)
{
    public Task<ProjectOpenPlan> InspectAsync(string directory, bool review = false,
        CancellationToken token = default, IProgress<string>? progress = null) =>
        InspectAsync(directory, review, token, progress, deferCubePresets: false);

    /// <summary>给导入窗口提前展示器件信息。带预设的工程必须完成预设读取后才能确认。</summary>
    public Task<ProjectOpenPlan> InspectForDialogAsync(string directory, bool review = false,
        CancellationToken token = default, IProgress<string>? progress = null) =>
        InspectAsync(directory, review, token, progress, deferCubePresets: true);

    private Task<ProjectOpenPlan> InspectAsync(string directory, bool review, CancellationToken token,
        IProgress<string>? progress, bool deferCubePresets) =>
        Task.Run(() => InspectCoreAsync(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), review, token, progress, deferCubePresets), token);

    private async Task<ProjectOpenPlan> InspectCoreAsync(string root, bool review, CancellationToken token, IProgress<string>? progress, bool deferCubePresets)
    {
        Task<CubeMxInspection> InspectCubeAsync() => deferCubePresets
            ? cubeMx.InspectLayoutAsync(root, token, progress) : cubeMx.InspectAsync(root, token, progress);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException("工程目录不存在或无法访问：" + root);
        }
        var manifest = PathBoundary.Resolve(root, ".studiox/project.json");
        if (File.Exists(manifest))
        {
            // 清单优先。即使损坏也不能自动退回首次导入覆盖现有项目。
            var project = await ProjectService.ReadForInspectionAsync(root, token);
            if (project.Kind == ProjectKind.Vendor)
            {
                // 用户已接管 CMake。即使再次选中当前工程，也不能重新发现 MDK 目标或覆盖根文件。
                if (project.Vendor!.StandaloneCMake)
                {
                    return new(root, project);
                }
                try
                {
                    if (project.Vendor!.Generator == LegacyMdkService.Generator)

                    {
                        return await LegacyMdkService.ReopenAsync(root, project, review, token);
                    }
                    var vendor = await VendorProjectService.InspectAsync(root, token);
                    if (project.Vendor!.Generator != vendor.Generator)

                    {
                        throw new StudioXException("VENDOR_CHANGED", "工程来源已改变，不能覆盖原厂商的工程记录。");
                    }
                    if (review)
                    {
                        return new(root, project, Vendor: vendor);
                    }
                    // 厂商重新导出后可能只移动了入口，旧 main.c 也可能还在磁盘。以有效构建清单为准。
                    var preview = await VendorProjectService.PreviewAsync(root, vendor, token);
                    return preview.Vendor!.StandaloneCMake || project.DeviceId != preview.DeviceId || project.Vendor != preview.Vendor ||
                        project.EntryFile != preview.EntryFile
                        ? new(root, project, Vendor: vendor) : new(root, project);
                }
                catch (Exception error) when (!review && error is StudioXException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    // 外部生成可能中断。让用户保留编辑、修复机会，实际构建和连接仍要求完整核对。
                    return new(root, project, Warning: $"已保留原厂商工程记录。{error.Message}");
                }
            }
            if (project.Kind != ProjectKind.CubeMx)
            {
                return new(root, project);
            }
            if (review)
            {
                return new(root, project, await InspectCubeAsync());
            }
            try
            {
                try
                {
                    await CubeMxImportService.EnsureCurrentAsync(root, project, token);
                    return new(root, project);
                }
                catch (StudioXException error) when (error.Code == "CUBEMX_CHANGED")
                {
                    // 重新生成后换了料号、名称或 .ioc，先核对变化再更新。
                    return new(root, project, await cubeMx.InspectAsync(root, token, progress));
                }
            }
            catch (Exception error) when (error is StudioXException or IOException or UnauthorizedAccessException)
            {
                // 生成未完成时仍可进入原工程修复文件。构建、下载和调试各自复核。
                return new(root, project, Warning: $"未更新 CubeMX 配置，已保留原工程记录。{error.Message}");
            }
        }
        if (Directory.Exists(manifest))

        {
            throw new StudioXException("PROJECT_FORMAT", "工程清单位置是目录，请检查 .studiox/project.json。");
        }

        var marker = FindGraphicalMarker(root, token);
        if (marker is null || GraphicalProjectAdapter.FromFile(marker) == GraphicalProjectAdapter.CubeMx &&
            !File.Exists(PathBoundary.Resolve(root, "CMakeLists.txt")) && await LegacyMdkService.IsMdkExportAsync(root, marker, token))
        {
            var targets = await LegacyMdkService.DiscoverAsync(root, token);
            if (targets.Count > 0)
            {
                return new(root, Mdk: targets);
            }
            if (marker is null)

            {
                throw new StudioXException("PROJECT_UNKNOWN", "未识别工程。请打开 StudioX、厂商图形工程或 Keil MDK ARM（.uvprojx、.uvproj）的源码根目录。");
            }
        }
        if (GraphicalProjectAdapter.FromFile(marker) == GraphicalProjectAdapter.CubeMx)

        {
            return new(root, CubeMx: await InspectCubeAsync());
        }
        return new(root, Vendor: await VendorProjectInspector.InspectAsync(root, marker, token));
    }

    internal static string FindMarker(string root, CancellationToken token) => FindGraphicalMarker(root, token)
        ?? throw new StudioXException("PROJECT_UNKNOWN", "未找到厂商图形配置文件，请检查工程根目录。");

    internal static string? FindGraphicalMarker(string root, CancellationToken token)
    {
        // 只查根目录，避免将 SDK 示例或构建缓存中的工程当作用户所选项目。
        string? marker = null;
        foreach (var file in Directory.EnumerateFiles(root))
        {
            token.ThrowIfCancellationRequested();
            if (GraphicalProjectAdapter.FromFile(file) is null)
            {
                continue;
            }
            if (marker is not null)

            {
                throw new StudioXException("PROJECT_AMBIGUOUS", $"目录中同时存在 {marker} 和 {Path.GetFileName(file)}，请选中只含一个图形配置的工程根目录。");
            }
            marker = Path.GetFileName(file);
        }
        if (marker is null)
        {
            if (File.Exists(PathBoundary.Resolve(root, "cmake/stm32cubemx/CMakeLists.txt")))

            {
                throw new StudioXException("CUBEMX_IOC", "检测到 STM32CubeMX 的 CMake 文件，但工程根目录缺少 .ioc，请检查生成结果。");
            }
        }
        return marker;
    }
}
