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
public sealed class CubeMxLauncher(string dataDirectory)
{
    public const string ExecutableName = "STM32CubeMX.exe";
    private string Preference => PathBoundary.Resolve(dataDirectory, "cubemx-launcher.json");

    public Task<string?> FindAsync(CancellationToken token) => Task.Run(async () =>
    {
        if (File.Exists(Preference))
        {
            try
            {
                var saved = await JsonStore.ReadBoundedAsync<string>(Preference, 32768, "CUBEMX_LAUNCHER", token);
                if (IsExecutable(saved))
                {
                    return saved;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or StudioXException)
            {
                Trace.TraceWarning("读取 CubeMX 路径失败，将重新检测安装位置。{0}", ex);
            }
        }
        return OperatingSystem.IsWindows() ? FindInstalled() : null;
    }, token);

    [SupportedOSPlatform("windows")]
    private static string? FindInstalled()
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
                Trace.TraceWarning("读取 CubeMX 安装位置失败。{0}", ex);
            }
        }
        // 只查询关联程序的路径，不能直接执行 .ioc 的打开命令（可能已关联到其他编辑器）。
        const uint executable = 2; // ASSOCSTR_EXECUTABLE
        var size = 32768u;
        var buffer = new StringBuilder((int)size);
        if (AssocQueryStringW(0, executable, ".ioc", "open", buffer, ref size) == 0 &&
            IsExecutable(buffer.ToString()))
        {
            return buffer.ToString();
        }
        var standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "STMicroelectronics", "STM32Cube", "STM32CubeMX", ExecutableName);
        return IsExecutable(standard) ? standard : null;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint association, string extension, string verb,
        [Out] StringBuilder output, ref uint length);

    private static bool IsExecutable(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
        Path.GetFileName(path).Equals(ExecutableName, StringComparison.OrdinalIgnoreCase) && File.Exists(path);

    internal static async Task<ProcessStartInfo> PrepareAsync(string directory, ProjectManifest project,
        string executable, CancellationToken token)
    {
        if (project.Kind != ProjectKind.CubeMx || project.CubeMx is null)

        {
            throw new StudioXException("CUBEMX_PROJECT", "请先打开已导入的 CubeMX 工程。");
        }
        var current = await CubeMxImportService.EnsureCurrentAsync(directory, project, token);
        if (!IsExecutable(executable))

        {
            throw new StudioXException("CUBEMX_LAUNCHER", $"请选择本机安装的 {ExecutableName}。");
        }

        // 不搜索 PATH，不从工程目录加载启动器或拼接命令行。只传 .ioc，不传生成或脚本参数。
        return new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            ArgumentList = { PathBoundary.Resolve(directory, current.IocFile) }
        };
    }

    public Task OpenAsync(string directory, ProjectManifest project, string executable, bool remember,
        CancellationToken token) => Task.Run(async () =>
    {
        var start = await PrepareAsync(directory, project, executable, token);
        token.ThrowIfCancellationRequested();
        try
        {
            using var process = Process.Start(start) ?? throw new StudioXException("CUBEMX_START", "未能启动 STM32CubeMX。");
        }
        catch (Win32Exception ex)
        {
            throw new StudioXException("CUBEMX_START", $"启动 STM32CubeMX 失败。{ex.Message}", ex);
        }
        if (!remember)
        {
            return;
        }
        try
        {
            await JsonStore.WriteAsync(Preference, executable, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StudioXException)
        {
            throw new StudioXException("CUBEMX_PREFERENCE", $"已启动 STM32CubeMX，但未能记住安装位置。{ex.Message}", ex);
        }
    }, token);
}
