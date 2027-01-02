namespace StudioX.Application;

using System.Text.Json;
using StudioX.Engine;
using StudioX.Engine.Arduino;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>聊天与灰字补全都按当前工程的锁定记录选取参考，不回退到同系列或其他版本。</summary>
public sealed class AiPackGuideService(PackRepository packs, ZephyrPackRepository zephyrPacks)
{
    public async Task<string?> ReadAsync(ProjectManifest project, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (project.Kind is ProjectKind.Vendor or ProjectKind.CubeMx || project.PackContentHash is not { Length: 64 })

        {
            return null;
        }
        try
        {
            if (project.Kind == ProjectKind.Arduino && (project.Arduino is null ||
                ArduinoBoard.Require(project.Arduino.BoardId).DeviceId != project.DeviceId))
            {
                return null;
            }
            if (project.Zephyr is { FormatVersion: 1 })

            {
                return await PackGuideStore.ReadAsync(zephyrPacks, project.PackId, project.PackVersion,
                                    project.PackContentHash, project.DeviceId, project.TemplateId, token).ConfigureAwait(false);
            }
            return await PackGuideStore.ReadAsync(packs, project.PackId, project.PackVersion,
                project.PackContentHash, project.DeviceId, project.TemplateId, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StudioXException or IOException or UnauthorizedAccessException
            or JsonException or ArgumentException or InvalidOperationException)
        {
            // 工程可在全局包已移除后继续使用。参考不可用时保留原功能，不放宽包校验。
            System.Diagnostics.Trace.TraceWarning("跳过器件包编程参考：{0}", ex.Message);
            return null;
        }
    }
}
