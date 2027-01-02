namespace StudioX.Application;

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>只由用户主动打开图形配置。外部编辑器的位置与工程、编译工具锁分开保存。</summary>
public sealed class ProjectConfigurationLauncher
{
    internal static readonly ProjectConfigurationLauncher CubeMx = new(
        GraphicalProjectAdapter.CubeMx, "CubeMX", CubeMxLauncher.ExecutableName, "cubemx-launcher.json",
        @"STMicroelectronics\STM32Cube\STM32CubeMX");
    private static readonly ProjectConfigurationLauncher At32 = new(
        GraphicalProjectAdapter.At32, "AT32 Work Bench", "AT32_Work_Bench.exe", "at32-launcher.json", "AT32 Work Bench");
    private static readonly ProjectConfigurationLauncher Py32 = new(
        GraphicalProjectAdapter.Py32, "PY32Studio", "PY32Studio.exe", "py32-launcher.json", "PY32Studio");
    private static readonly ProjectConfigurationLauncher Gd32 = new(
        GraphicalProjectAdapter.Gd32, "GD32EB", "GD32EmbeddedBuilder.exe", "gd32-launcher.json", "GD32EB");

    private readonly string extension;
    private readonly string preferenceFile;
    private readonly string installFolder;
    public string DisplayName
    {
        get;
    }
    public string Caption
    {
        get;
    }
    public string ExecutableName
    {
        get;
    }
    public bool OpensFile => this != Gd32;
    private string ErrorPrefix => this == CubeMx ? "CUBEMX" : "VENDOR";

    private ProjectConfigurationLauncher(GraphicalProjectAdapter adapter, string caption, string executable,
        string preferenceFile, string installFolder)
    {
        DisplayName = adapter.Generator;
        Caption = caption;
        ExecutableName = executable;
        extension = adapter.Extension;
        this.preferenceFile = preferenceFile;
        this.installFolder = installFolder;
    }

    // CubeMX 导出的 MDK 工程同时保留两种入口。工具栏和再生成保护只使用对应的 .ioc。
    public static string? IocFile(ProjectManifest? project) =>
        GraphicalProjectAdapter.For(project) == GraphicalProjectAdapter.CubeMx ? GraphicalProjectAdapter.ConfigurationFile(project) : null;

    public static ProjectConfigurationLauncher? For(ProjectManifest? project)
    {
        var adapter = GraphicalProjectAdapter.For(project);
        if (adapter == GraphicalProjectAdapter.CubeMx)
        {
            return CubeMx;
        }
        if (adapter == GraphicalProjectAdapter.At32)
        {
            return At32;
        }
        if (adapter == GraphicalProjectAdapter.Py32)
        {
            return Py32;
        }
        return adapter == GraphicalProjectAdapter.Gd32 ? Gd32 : null;
    }

    private string Preference(string dataDirectory) => PathBoundary.Resolve(dataDirectory, preferenceFile);

    public Task<string?> FindAsync(string dataDirectory, CancellationToken token) => Task.Run(async () =>
    {
        if (File.Exists(Preference(dataDirectory)))
        {
            try
            {
                var saved = await JsonStore.ReadBoundedAsync<string>(Preference(dataDirectory), 32768, ErrorPrefix + "_LAUNCHER", token);
                if (IsExecutable(saved))
                {
                    return saved;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or StudioXException)
            {
                Trace.TraceWarning("读取配置软件路径失败，将重新检测安装位置。{0}", ex);
            }
        }
        return OperatingSystem.IsWindows() ? FindInstalled() : null;
    }, token);

    [SupportedOSPlatform("windows")]
    private string? FindInstalled()
    {
        foreach (var hive in new[] { "HKEY_CURRENT_USER", "HKEY_LOCAL_MACHINE" })
        {
            try
            {
                var key = $@"{hive}\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{ExecutableName}";
                var path = (Registry.GetValue(key, "", null) as string)?.Trim().Trim('"');
                if (IsExecutable(path))
                {
                    return path;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                Trace.TraceWarning("读取配置软件安装位置失败。{0}", ex);
            }
        }
        // 只查询关联程序的路径，不能直接执行文件关联命令（可能已关联到其他编辑器）。
        const uint executable = 2; // ASSOCSTR_EXECUTABLE
        var size = 32768u;
        var buffer = new StringBuilder((int)size);
        if (AssocQueryStringW(0, executable, extension, "open", buffer, ref size) == 0 &&
            IsExecutable(buffer.ToString()))
        {
            return buffer.ToString();
        }
        foreach (var location in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            var standard = Path.Combine(Environment.GetFolderPath(location), installFolder, ExecutableName);
            if (IsExecutable(standard))
            {
                return standard;
            }
        }
        return null;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint association, string extension, string verb,
        [Out] StringBuilder output, ref uint length);

    private bool IsExecutable(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && path[0] is not ('\\' or '/') &&
        Path.GetFileName(path).Equals(ExecutableName, StringComparison.OrdinalIgnoreCase) && File.Exists(path);

    internal async Task<(string Path, string? Warning)> CheckConfigurationAsync(string directory, ProjectManifest project,
        CancellationToken token)
    {
        if (For(project) != this)

        {
            throw new StudioXException(ErrorPrefix + "_PROJECT", $"请先打开对应的 {DisplayName} 工程。");
        }
        if (project.Kind == ProjectKind.Vendor)
        {
            return await VendorProjectService.ConfigurationForEditorAsync(directory, project, token);
        }
        var current = await CubeMxImportService.EnsureCurrentAsync(directory, project, token);
        return (PathBoundary.Resolve(directory, current.IocFile), current.KeepUserCode == false
            ? "CubeMX 未启用 Keep User Code，重新生成可能清空用户区。" : null);
    }

    internal async Task<ProcessStartInfo> PrepareAsync(string directory, ProjectManifest project,
        string executable, CancellationToken token)
    {
        var (configuration, _) = await CheckConfigurationAsync(directory, project, token);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        if (!IsExecutable(executable) || Path.GetFullPath(executable).StartsWith(root, StringComparison.OrdinalIgnoreCase))

        {
            throw new StudioXException(ErrorPrefix + "_LAUNCHER", $"请选择安装在工程目录之外的本机 {ExecutableName}。");
        }

        // 不执行目录、文件关联中的命令或工程参数。GD32EB 的 GDC 编辑器需要工作区 IProject，
        // 不把工程目录当成 Eclipse 工作区，也不擅自导入或转换 .gdc。
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false
        };
        if (OpensFile)
        {
            start.ArgumentList.Add(configuration);
        }
        return start;
    }

    public Task OpenAsync(string dataDirectory, string directory, ProjectManifest project, string executable, bool remember,
        CancellationToken token) => Task.Run(async () =>
    {
        var start = await PrepareAsync(directory, project, executable, token);
        token.ThrowIfCancellationRequested();
        try
        {
            using var process = Process.Start(start) ?? throw new StudioXException(ErrorPrefix + "_START", $"未能启动 {DisplayName}。");
        }
        catch (Win32Exception ex)
        {
            throw new StudioXException(ErrorPrefix + "_START", $"启动 {DisplayName} 失败。{ex.Message}", ex);
        }
        if (!remember)
        {
            return;
        }
        try
        {
            await JsonStore.WriteAsync(Preference(dataDirectory), executable, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StudioXException)
        {
            throw new StudioXException(ErrorPrefix + "_PREFERENCE", $"已启动 {DisplayName}，但未能记住安装位置。{ex.Message}", ex);
        }
    }, token);
}
