namespace StudioX.Application.Mcp;

using System.Collections.Concurrent;
using System.Text.Json;
using StudioX.Foundation;
using static ExternalProjectPathPolicy;

/// <summary>外部授权只在本会话、本次授权代次和原来的物理目录内有效。替换同名目录不继承授权。</summary>
internal sealed class ExternalProjectAccess(McpSessionContext context)
{
    private sealed record Grant(string Directory, WindowsFileIdentity Identity, long Epoch);
    private readonly ConcurrentDictionary<string, Grant> externalRoots = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim externalOpenGate = new(1, 1);
    private long Epoch => context.AgentEditor?.ExternalAccessEpoch ?? 0;
    private static StudioXException Expired() => new("MCP_EXTERNAL_GRANT",
        "外部目录未授权、已撤销或已被替换。请重新核对目录并使用 external_project_open。");

    private static WindowsFileIdentity DirectoryIdentity(string root)
    {
        try
        {
            return WindowsFileIdentity.Read(root) ?? throw Expired();
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new StudioXException("MCP_EXTERNAL_GRANT", "无法核对外部目录身份，已停止访问。", error);
        }
    }

    internal async Task<string> OpenAsync(string directory, CancellationToken cancellationToken = default)
    {
        await context.Workspace.RequireWorkspaceProjectAsync(cancellationToken).ConfigureAwait(false);
        var epoch = Epoch;
        var requested = await Task.Run(() =>
        {
            var root = ValidateExternalRoot(directory);
            if (root.Equals(context.Project, StringComparison.OrdinalIgnoreCase))

            {
                throw new StudioXException("MCP_EXTERNAL_ROOT", "当前工程请使用 project_* 工具。");
            }
            return new Grant(root, DirectoryIdentity(root), epoch);
        }, cancellationToken).ConfigureAwait(false);

        await externalOpenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (epoch != Epoch)
            {
                throw Expired();
            }
            foreach (var (id, grant) in externalRoots)
            {
                if (grant.Epoch != Epoch)
                {
                    Close(id);
                    continue;
                }
                if (!grant.Directory.Equals(requested.Directory, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (requested.Identity != grant.Identity)
                {
                    Close(id);
                    continue;
                }
                return Receipt(id, await RequireExternalRootAsync(id, cancellationToken).ConfigureAwait(false), true);
            }
            if (externalRoots.Count >= 8)
            {
                Prune();
                if (externalRoots.Count >= 8)

                {
                    throw new StudioXException("MCP_EXTERNAL_ROOTS", "本次会话最多同时读取 8 个外部目录。可用 external_project_close 撤销不用的目录。");
                }
            }
            await context.RequireApprovalAsync("external_project_open",
                $"允许本次工程 MCP 会话只读浏览、搜索和读取外部目录：{requested.Directory}。复制进工程另需写入权限。",
                StudioXMcpPermission.ExternalRead, cancellationToken).ConfigureAwait(false);
            if (epoch != Epoch || DirectoryIdentity(ValidateExternalRoot(requested.Directory)) != requested.Identity)

            {
                throw Expired();
            }
            cancellationToken.ThrowIfCancellationRequested();
            var rootId = Guid.NewGuid().ToString("N");
            externalRoots[rootId] = requested;
            return Receipt(rootId, requested.Directory, false);
        }
        finally
        {
            externalOpenGate.Release();
        }
    }

    private static string Receipt(string rootId, string directory, bool alreadyApproved) =>
        JsonSerializer.Serialize(new
        {
            rootId,
            directory,
            readOnly = true,
            alreadyApproved
        });

    internal async Task<string> ListRootsAsync(CancellationToken cancellationToken = default)
    {
        await context.Workspace.RequireWorkspaceProjectAsync(cancellationToken).ConfigureAwait(false);
        Prune();
        return JsonSerializer.Serialize(new
        {
            roots = externalRoots.OrderBy(item => item.Value.Directory, StringComparer.OrdinalIgnoreCase)
                .Select(item => new { rootId = item.Key, directory = item.Value.Directory, readOnly = true }).ToArray()
        });
    }

    private void Prune()
    {
        foreach (var id in externalRoots.Keys)
        {
            try
            {
                RequireCurrent(id);
            }
            catch (StudioXException)
            {
                Close(id);
            }
        }
    }

    internal Task<string> RequireExternalRootAsync(string rootId, CancellationToken token) =>
        Task.Run(() => RequireCurrent(rootId), token);

    internal string RequireCurrent(string rootId)
    {
        if (string.IsNullOrWhiteSpace(rootId) || !externalRoots.TryGetValue(rootId, out var grant))

        {
            throw Expired();
        }
        try
        {
            var root = ValidateExternalRoot(grant.Directory);
            if (grant.Epoch != Epoch || DirectoryIdentity(root) != grant.Identity || !externalRoots.ContainsKey(rootId))

            {
                throw Expired();
            }
            return root;
        }
        catch (Exception error) when (error is StudioXException or IOException or UnauthorizedAccessException)
        {
            Close(rootId);
            if (error is StudioXException)
            {
                throw;
            }
            throw new StudioXException("MCP_EXTERNAL_GRANT", "外部目录已不可访问，授权已撤销。", error);
        }
    }

    internal bool Close(string rootId) => !string.IsNullOrWhiteSpace(rootId) && externalRoots.TryRemove(rootId, out _);
    internal void ClearGrants() => externalRoots.Clear();
}
