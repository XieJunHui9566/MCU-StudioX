namespace StudioX.Application;

using StudioX.Engine;
using StudioX.Foundation;

/// <summary>新建与打开工程共用同一份用户偏好。只在确认没有仓库时初始化，不暂存或提交文件。</summary>
public sealed class ProjectGitService(GitRepositoryService git, string dataDirectory)
{
    private sealed record Preference(int FormatVersion, bool? Enabled);
    private readonly SemaphoreSlim gate = new(1, 1);
    private string SettingsPath => PathBoundary.Resolve(dataDirectory, "project-git.json");

    public async Task<bool> IsEnabledAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var path = SettingsPath;
        if (!File.Exists(path))
        {
            return true;
        }
        var settings = await JsonStore.ReadBoundedAsync<Preference>(path, 4096, "GIT_PREFERENCE", token).ConfigureAwait(false);
        if (settings is not { FormatVersion: 1, Enabled: { } enabled })

        {
            throw new StudioXException("GIT_PREFERENCE", "Git 自动建仓设置无效，未初始化工程仓库。");
        }
        return enabled;
    }

    public async Task SetEnabledAsync(bool enabled, CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await JsonStore.WriteAsync(SettingsPath, new Preference(1, enabled), token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    // 目录可能在慢盘上，已有仓库走纯文件系统检查，不在工作台线程探测或启动 Git。
    public Task<bool> EnsureInitializedAsync(string root, CancellationToken token = default) => Task.Run(async () =>
    {
        await gate.WaitAsync(token);
        try
        {
            if (!await IsEnabledAsync(token))
            {
                return false;
            }
            return await git.InitializeUnversionedProjectAsync(root, token);
        }
        finally
        {
            gate.Release();
        }
    }, token);
}
