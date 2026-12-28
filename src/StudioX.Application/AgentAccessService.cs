namespace StudioX.Application;

using System.Security.Cryptography;
using System.Text;
using StudioX.Application.Mcp;
using StudioX.Foundation;

/// <summary>授权按工程保存；模式只决定是否询问，不绕过工具业务校验。</summary>
public sealed class AgentAccessService(string dataDirectory)
{
    public static bool Allows(AgentAccessMode mode, StudioXMcpApprovalRequest request) =>
        request.Tool != "editor_save_user_documents" && Allows(mode, request.Permission);

    public static bool Allows(AgentAccessMode mode, StudioXMcpPermission permission) => Enum.IsDefined(permission) &&
        permission != StudioXMcpPermission.CheckpointRestore &&
        (mode == AgentAccessMode.FullAccess || mode == AgentAccessMode.FullAuthorization &&
            permission is StudioXMcpPermission.FileWrite or StudioXMcpPermission.Build or StudioXMcpPermission.GitWrite);

    public async Task<AgentAccessMode> LoadAsync(string project, CancellationToken token = default)
    {
        var binding = ProjectBinding(project);
        if (binding == null)
        {
            return AgentAccessMode.Review;
        }
        var file = FilePath(binding);
        var value = File.Exists(file) ? await JsonStore.ReadAsync<AgentAccessMode>(file, token) : AgentAccessMode.Review;
        return Enum.IsDefined(value) ? value : AgentAccessMode.Review;
    }

    public Task SaveAsync(string project, AgentAccessMode mode, CancellationToken token = default, string? expectedBinding = null)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }
        var binding = ProjectBinding(project);
        if (binding == null || expectedBinding != null && expectedBinding != binding)

        {
            throw new StudioXException("AGENT_PROJECT_CHANGED", "无法确认工程目录身份，已停用自动授权。");
        }
        return JsonStore.WriteAsync(FilePath(binding), mode, token);
    }

    // 路径可能被其他工程复用。绑定目录及元数据目录身份，不因正常原子保存 project.json 失效。
    public static string? ProjectBinding(string project)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project));
            if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }
            var metadata = PathBoundary.Resolve(root, ".studiox");
            if (WindowsFileIdentity.Read(root) is not { } directory || WindowsFileIdentity.Read(metadata) is not { } state)

            {
                return null;
            }
            var identity = root.ToUpperInvariant() + "\0" + directory.Value + "\0" + state.Value;
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or StudioXException)
        {
            return null;
        }
    }

    private string FilePath(string binding) => Path.Combine(dataDirectory, "agent-access", binding + ".json");
}
