namespace StudioX.Application;

using System.Diagnostics;
using StudioX.Engine;

/// <summary>保留 CubeMX 专用调用入口，与工作台共用启动校验和既有路径偏好。</summary>
public sealed class CubeMxLauncher(string dataDirectory)
{
    public const string ExecutableName = "STM32CubeMX.exe";

    public Task<string?> FindAsync(CancellationToken token) =>
        ProjectConfigurationLauncher.CubeMx.FindAsync(dataDirectory, token);

    internal static Task<ProcessStartInfo> PrepareAsync(string directory, ProjectManifest project,
        string executable, CancellationToken token) =>
        ProjectConfigurationLauncher.CubeMx.PrepareAsync(directory, project, executable, token);

    public Task OpenAsync(string directory, ProjectManifest project, string executable, bool remember, CancellationToken token) =>
        ProjectConfigurationLauncher.CubeMx.OpenAsync(dataDirectory, directory, project, executable, remember, token);
}
