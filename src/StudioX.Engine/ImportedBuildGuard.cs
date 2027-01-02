namespace StudioX.Engine;

using System.Security.Cryptography;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

/// <summary>外部配置工具可在读板或加载符号期间重新生成工程。正式启动前仍须匹配准备时的构建。</summary>
internal sealed record ImportedBuildGuard(ProjectManifest Project, string SourceStamp, ToolchainLock Tools, BuiltImage Image,
    long Length, string? MapSha256 = null)
{
    internal async Task<IDisposable> AcquireAsync(string root, string snapshot, ToolWorkspace? workspace, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            // 只长期持有本次会话实际使用的副本。不要锁住用户代码或阻塞后续编译替换发布产物。
            var active = workspace is null ? snapshot : PathBoundary.Resolve(workspace.DirectoryPath, Path.GetFileName(snapshot));
            var lease = File.OpenRead(active);
            try
            {
                await VerifyImageAsync(lease, token);
                if (await DebugSourceStamp.ComputeAsync(root, token) != SourceStamp)

                {
                    throw Changed();
                }
                await using var published = File.OpenRead(PathBoundary.Resolve(root, Image.RelativePath));
                await VerifyImageAsync(published, token);

                // 输入相同也可能发生重新编译失败、切换预设或替换构建记录。最后核对凭据及其归属。
                var receipt = await JsonStore.ReadAsync<BuildReceipt>(PathBoundary.Resolve(root, BuildReceipt.RelativePath), token);
                if (receipt.Project != Project || receipt.SourceStamp != SourceStamp || receipt.ToolFingerprint != Tools.Fingerprint ||
                    receipt.Images is not [var current] || current != Image ||
                    await JsonStore.ReadAsync<ToolchainLock>(PathBoundary.Resolve(root, ".studiox/toolchain.lock.json"), token) != Tools ||
                    await ProjectService.ReadAsync(root, token) != Project)

                {
                    throw Changed();
                }
                // PY32 的应用写入上限来自同次链接，用户确认或读板期间替换 MAP 也应撤销这次准备。
                if (MapSha256 is not null)
                {
                    if (receipt.AnalysisInputs?.GetValueOrDefault(Py32PackTarget.LinkMap) != MapSha256)

                    {
                        throw Changed();
                    }
                    await using var map = File.OpenRead(PathBoundary.Resolve(root, Py32PackTarget.LinkMap));
                    if (!await Py32PackTarget.MatchesMapAsync(map, MapSha256, token))

                    {
                        throw Changed();
                    }
                }
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            throw Changed(error);
        }
    }

    private async Task VerifyImageAsync(FileStream file, CancellationToken token)
    {
        if (file.Length != Length || !Convert.ToHexString(await SHA256.HashDataAsync(file, token))
            .Equals(Image.Sha256, StringComparison.OrdinalIgnoreCase))

        {
            throw Changed();
        }
    }

    private static StudioXException Changed(Exception? cause = null) =>
        new("IMPORTED_BUILD_STALE", "准备连接期间工程、构建记录或固件已变化或无法核对。请等待代码生成结束后重新编译。", cause);
}
