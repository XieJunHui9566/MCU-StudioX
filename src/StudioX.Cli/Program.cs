using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;
using StudioX.Application;
using StudioX.Application.Mcp;
using StudioX.Cli;
using StudioX.Engine;
using StudioX.Extensions;
using StudioX.Foundation;
using StudioX.Packages;

Console.OutputEncoding = new UTF8Encoding(false);
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};
try
{
    // 只有用户目录中的独立副本可以接管重启更新。该副本不能再占用待更新安装的读锁。
    if (args is ["--studiox-update-worker"])
    {
        return StudioX.Application.Updates.RestartWorker.Run();
    }
    using var activity = InstallationActivity.EnterApplication();
    switch (args)
    {
        case ["help"] or ["--help"] or ["-h"]:
            ShowHelp();
            return 0;
        case ["mcp", var mcpProject, .. var mcpArguments]:
            var grants = ExternalMcpAuthorizer.ParseGrants(ref mcpArguments);
            await RunMcpAsync(mcpProject,
                mcpArguments.Length == 0 ? null : mcpArguments[0],
                mcpArguments.Length < 2 ? null : mcpArguments[1], grants, cancel.Token);
            return 0;
        case ["pack", var source, var output]:
            await PackArchiveWriter.WriteAsync(source, output, cancel.Token);
            Console.WriteLine(Path.GetFullPath(output));
            break;
        case ["plugin", "pack", var source, var output]:
            await PluginRepository.PackAsync(source, output, cancel.Token);
            Console.WriteLine(Path.GetFullPath(output));
            break;
        case ["plugin", var operation, var runtime, var data, .. var pluginArguments]:
            ToolWorkspace.Configure(data);
            await using (var pluginServices = new WorkbenchService(runtime, data))
            {
                switch (operation, pluginArguments)
                {
                    case ("list", []):
                        Print(await pluginServices.PluginManager.ListAsync(cancel.Token));
                        break;
                    case ("import", [var archive]):
                        Print(await pluginServices.PluginManager.ImportAsync(archive, cancel.Token));
                        break;
                    case ("enable" or "disable", [var id]):
                        await pluginServices.PluginManager.SetEnabledAsync(id, operation == "enable", cancel.Token);
                        break;
                    case ("remove", [var id]):
                        await pluginServices.PluginManager.UninstallAsync(id, cancel.Token);
                        break;
                    default:
                        throw new StudioXException("PLUGIN_ARGUMENTS", "plugin list/import/enable/disable/remove 参数无效。");
                }
            }
            break;
        case ["import", var archive, var repository]:
            Print(await new PackRepository(repository).ImportAsync(archive, cancel.Token));
            break;
        case ["inspect-tool-archive", var archive, var output]:
            ToolchainArchiveFormat.ValidateFileName(archive);
            await using (var file = File.OpenRead(archive))
            {
                using (var container = ToolchainArchive.Open(file, cancel.Token))
                {
                    var bytes = await container.ReadManifestAsync(cancel.Token);
                    var offset = bytes is [0xef, 0xbb, 0xbf, ..] ? 3 : 0;
                    var manifest = JsonSerializer.Deserialize<ToolsetManifest>(bytes.AsSpan(offset), JsonStore.Options)
                        ?? throw new StudioXException("TOOLS_ARCHIVE", "工具清单为空。");
                    _ = manifest.Identity;
                    if (manifest.Sha256 is null || manifest.Executables is null)
                    {
                        throw new StudioXException("TOOLS_IDENTITY", "组件清单不完整。");
                    }
                    container.ValidateIndex(manifest.Sha256);
                    // 制作目录复用 IDE 的容器边界检查；只读元数据，不导入或运行工具。
                    await using var receipt = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await JsonSerializer.SerializeAsync(receipt, new
                    {
                        manifest,
                        installedBytes = container.Bytes,
                        container = container.Container
                    }, JsonStore.Options, cancel.Token);
                }
            }
            break;
        case ["create", var repository, var packId, var version, var device, var template, var name, var destination]:
            var pack = (await new PackRepository(repository).ListCatalogAsync(cancel.Token)).Single(p => p.Manifest.Id == packId && p.Manifest.Version == version);
            Print(await new ProjectService().CreateAsync(pack, device, template, name, destination, cancel.Token));
            break;
        case ["project-info", var infoProject]:
            Print(await ProjectService.ReadAsync(infoProject, cancel.Token));
            break;
        case ["list-files", var listProject]:
            _ = await ProjectService.ReadAsync(listProject, cancel.Token);
            Print(new ProjectFileService().List(listProject));
            break;
        case ["list-files", var listProject, var relativeDirectory]:
            _ = await ProjectService.ReadAsync(listProject, cancel.Token);
            Print(new ProjectFileService().List(listProject, relativeDirectory));
            break;
        case ["read-file", var readProject, var relativePath]:
            _ = await ProjectService.ReadAsync(readProject, cancel.Token);
            var document = await new ProjectFileService().ReadAsync(readProject, relativePath, cancel.Token);
            Print(new
            {
                document.RelativePath,
                document.Text,
                Encoding = document.Encoding.WebName,
                document.DiskHash,
                document.IsReadOnly,
                document.ReadOnlyReason
            });
            break;
        case ["build", var project, var toolsets]:
            var report = await new BuildService(new ToolsetCatalog(toolsets)).BuildAsync(project, new Progress<string>(Console.WriteLine), cancel.Token);
            Console.WriteLine(report.Log);
            Print(report.Artifacts);
            return report.Success ? 0 : 1;
        case ["inspect-project", var source, var toolsets]:
            var inspector = new ProjectDirectoryInspector(new CubeMxImportService(new ToolsetCatalog(toolsets)));
            Print(await inspector.InspectAsync(source, token: cancel.Token));
            break;
        case ["import-vendor", var source, var toolsets]:
            var opened = await new ProjectDirectoryInspector(new CubeMxImportService(new ToolsetCatalog(toolsets)))
                .InspectAsync(source, token: cancel.Token);
            if (opened.Existing?.Vendor?.StandaloneCMake == true)
            {
                await VendorProjectService.CheckAsync(opened.Directory, opened.Existing, cancel.Token);
                Print(opened.Existing);
                break;
            }
            if (opened.Mdk is { } mdkTargets)
            {
                if (mdkTargets is not [var selected])

                {
                    throw new StudioXException("MDK_TARGET", "存在多个 MDK 目标，请在 IDE 的「打开工程」中选择。");
                }
                var converted = await LegacyMdkService.PreviewAsync(opened.Directory, selected, cancel.Token);
                if (opened.Existing is { } current && (current.DeviceId != converted.DeviceId ||
                    current.Vendor?.ConfigurationFile != selected.File || current.Vendor.TargetName != selected.Name))

                {
                    throw new StudioXException("MDK_CHANGED", "已保存的 MDK 目标发生变化，请在 IDE 的「打开工程」中核对后更新。");
                }
                Print(await VendorProjectService.ImportAsync(opened.Directory, converted, opened.Existing, cancel.Token));
                break;
            }
            var vendor = opened.Vendor ?? throw new StudioXException("VENDOR_IMPORT", "仅支持未导入的厂商图形工程。");
            var preview = await VendorProjectService.PreviewAsync(opened.Directory, vendor, cancel.Token);
            if (opened.Existing is { } saved && (saved.DeviceId != preview.DeviceId ||
                saved.Vendor?.ConfigurationFile != preview.Vendor!.ConfigurationFile || saved.Vendor?.TargetName != preview.Vendor.TargetName))

            {
                throw new StudioXException("VENDOR_CHANGED", "原厂工程目标发生变化，请在 IDE 的「打开工程」中核对后更新。");
            }
            Print(await VendorProjectService.ImportAsync(opened.Directory, preview, opened.Existing, cancel.Token));
            break;
        case ["inspect-cubemx", var source, var toolsets]:
            Print(await new CubeMxImportService(new ToolsetCatalog(toolsets)).InspectAsync(source, cancel.Token));
            break;
        case ["import-cubemx", var source, var toolsets, var preset]:
            Print(await new CubeMxImportService(new ToolsetCatalog(toolsets)).ImportAsync(source, preset == "-" ? null : preset, token: cancel.Token));
            break;
        case ["decode", var host, var manifest, var payload]:
            Print(await new PluginClient(host).DecodeAsync(manifest, Encoding.UTF8.GetBytes(payload), cancel.Token));
            break;
        default:
            ShowHelp();
            return 2;
    }
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("CANCELLED");
    return 130;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex is StudioXException studio ? $"{studio.Code}: {studio.Message}" + (studio.InnerException is null ? "" : Environment.NewLine + studio.InnerException) : ex.ToString());
    return 1;
}
static void Print<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, JsonStore.Options));
static async Task RunMcpAsync(string project, string? runtimeArgument, string? dataArgument,
    IReadOnlySet<StudioXMcpPermission> grants, CancellationToken token)
{
    if (!Path.IsPathFullyQualified(project))
    {
        throw new StudioXException("MCP_PROJECT", "MCP 工程路径必须是绝对路径。");
    }
    var projectDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project));
    if (!Directory.Exists(projectDirectory) ||
        (File.GetAttributes(projectDirectory) & FileAttributes.ReparsePoint) != 0)
    {
        throw new StudioXException("MCP_PROJECT", "MCP 工程不存在或是链接目录。");
    }
    _ = await ProjectService.ReadAsync(projectDirectory, token);

    // 便携版将 MCP 主机放在 runtime/mcp-host，开发环境组件位于其父目录 runtime。
    var runtimeDirectory = Path.GetFullPath(runtimeArgument is null
        ? Path.Combine(AppContext.BaseDirectory, "..") : runtimeArgument);
    if (!Directory.Exists(runtimeDirectory))
    {
        throw new StudioXException("MCP_RUNTIME", $"MCP 运行时目录不存在：{runtimeDirectory}");
    }
    if (dataArgument is not null && !Path.IsPathFullyQualified(dataArgument))
    {
        throw new StudioXException("MCP_DATA", "MCP 用户数据目录必须是绝对路径。");
    }
    var dataDirectory = dataArgument is null
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCUStudioX")
        : Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataArgument));
    if (File.Exists(dataDirectory) || (Directory.Exists(dataDirectory) &&
            (File.GetAttributes(dataDirectory) & FileAttributes.ReparsePoint) != 0))
    {
        throw new StudioXException("MCP_DATA", "MCP 用户数据目录不能是文件或链接目录。");
    }
    ToolWorkspace.Configure(dataDirectory);
    await using var services = new WorkbenchService(runtimeDirectory, dataDirectory);
    await using var tools = new StudioXMcpTools(services, projectDirectory, new ExternalMcpAuthorizer(projectDirectory, grants, dataArgument != null));
    await tools.InitializePluginsAsync(token);
    await using var server = McpServer.Create(new StdioServerTransport("MCU StudioX"),
        new McpServerOptions { ToolCollection = [.. tools.CreateToolCollection()] });
    await server.RunAsync(token);
}
static void ShowHelp() => Console.WriteLine("""
    StudioX CLI
      pack <source> <output.mcupack>
      import <pack> <repository>
      create <repository> <pack-id> <version> <device> <template> <name> <destination>
      project-info <project>
      list-files <project> [relative-directory]
      read-file <project> <relative-path>
      mcp <absolute-project> [runtime-directory [absolute-data-directory]] [--allow=Build,FileWrite,...]
      build <project> <toolsets-root>
      inspect-tool-archive <archive.mcutoolchain|archive.studioxtools> <new-receipt.json>
      inspect-project <source> <toolsets-root>
      import-vendor <source> <toolsets-root>
      inspect-cubemx <source> <toolsets-root>
      import-cubemx <source> <toolsets-root> <preset|->
      decode <host.exe> <plugin.json> <text>
      plugin pack <published-directory> <output.studioxplugin>
      plugin list <runtime-directory> <data-directory>
      plugin import <runtime-directory> <data-directory> <archive.studioxplugin>
      plugin enable|disable|remove <runtime-directory> <data-directory> <plugin-id>
      help

    The MCP command is a stdio server; stdout is reserved for protocol messages.
    MCP user data defaults to the current Windows user's MCUStudioX directory.
    Starting MCP authorizes tools within the bound project session, without popup dialogs.
    Tools still validate paths, hashes, device identity and explicit action arguments.
    Read-only commands return JSON on stdout. Paths within a project use forward slashes.
    Plugin enable trusts the installed code to execute with the current user's permissions.
    """);
