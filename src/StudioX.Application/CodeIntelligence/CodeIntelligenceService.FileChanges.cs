namespace StudioX.Application.CodeIntelligence;

using StudioX.Application.Editing;
using StudioX.Foundation;

public sealed partial class CodeIntelligenceService
{
    /// <summary>磁盘变化与编辑缓冲区共享诊断修订；普通写入不重启语言进程。</summary>
    public async Task RefreshFilesAsync(ProjectChangeBatch batch, CancellationToken token = default)
    {
        if (!batch.AnalysisChanged)
        {
            return;
        }
        InvalidateDiagnostics();
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!string.Equals(analysisDirectory, batch.Directory, StringComparison.OrdinalIgnoreCase) || DiagnosticsSuspended)
            {
                return;
            }
            // 缓存命中的异步读取可能同步完成；即使锁空闲，也不能让大批路径检查和配置重载占住调度线程。
            await Task.Run(() => RefreshFilesCoreAsync(batch, token), token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RefreshFilesCoreAsync(ProjectChangeBatch batch, CancellationToken token)
    {
        // 以当前实际装载的数据库为准。未配置的 SDK 也可能使用自动发现，反之原生配置由签名变化触发重载。
        if (batch.RequiresRescan || navigationInputs != null && NeedsRediscovery(batch, navigationInputs, token))
        {
            await StartCoreAsync(batch.Directory, token).ConfigureAwait(false);
            return;
        }
        await RefreshEnvironmentCoreAsync(token).ConfigureAwait(false);
        if (connection is null || !IsReady)
        {
            return;
        }

        var changes = new List<object>(batch.Changes.Count);
        foreach (var change in batch.Changes)
        {
            token.ThrowIfCancellationRequested();
            if (change.Kind == ProjectFileChangeKind.Renamed)

            {
                changes.Add(new
                {
                    uri = new Uri(ResolveDocumentPath(change.PreviousPath!)).AbsoluteUri,
                    type = 3
                });
            }
            var kind = change.Kind switch
            {
                ProjectFileChangeKind.Created or ProjectFileChangeKind.Renamed => 1,
                ProjectFileChangeKind.Deleted => 3,
                _ => 2
            };
            changes.Add(new
            {
                uri = new Uri(ResolveDocumentPath(change.Path)).AbsoluteUri,
                type = kind
            });
        }
        await connection.NotifyAsync("workspace/didChangeWatchedFiles", new
        {
            changes
        }, token).ConfigureAwait(false);
    }

    private static bool NeedsRediscovery(ProjectChangeBatch batch, NavigationInputs inputs, CancellationToken token)
    {
        foreach (var change in batch.Changes)
        {
            token.ThrowIfCancellationRequested();
            if (change.Kind == ProjectFileChangeKind.Changed)
            {
                continue;
            }
            if (change.PreviousPath is { } previous && inputs.Contains(previous))
            {
                return true;
            }
            if (change.Kind == ProjectFileChangeKind.Deleted)
            {
                if (inputs.Contains(change.Path))
                {
                    return true;
                }
                continue;
            }

            // 原子保存可能只留下“创建”事件。已索引文件的同路径替换仍通知 clangd，无需重启。
            var path = change.Path;
            FileInfo file;
            try
            {
                file = new FileInfo(PathBoundary.Resolve(batch.Directory, path));
            }
            catch (StudioXException error) when (error.Code == "PATH_LINK")
            {
                // 路径可能已被换成链接。让完整发现流程排除链接及其子树，不向语言服务发送该路径。
                return true;
            }
            if (file.Attributes == (FileAttributes)(-1))
            {
                if (inputs.Contains(path))
                {
                    return true;
                }
                continue;
            }
            if ((file.Attributes & FileAttributes.Directory) != 0)
            {
                if (inputs.Contains(path) || IsNavigationDirectory(Path.GetFileName(path), path))
                {
                    return true;
                }
                continue;
            }
            var eligible = IsNavigationSource(path) && file.Length <= MaximumSourceBytes;
            if (inputs.Directories.Contains(path) || inputs.Sources.Contains(path) != eligible)
            {
                return true;
            }
        }
        return false;
    }
}
