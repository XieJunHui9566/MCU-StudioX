namespace StudioX.Desktop;

using System.Windows;
using StudioX.Application;
using StudioX.Application.Mcp;

public partial class MainWindow
{
    private AiApprovalPresenter? aiApprovalPresenter;
    private CancellationTokenSource? aiApprovalLifetime;

    private void CancelAiApprovals()
    {
        var lifetime = aiApprovalLifetime;
        aiApprovalLifetime = null;
        lifetime?.Cancel();
        lifetime?.Dispose();
    }

    private async Task<bool> RequestAiMcpApprovalAsync(
        StudioXMcpApprovalRequest request, int generation, CancellationToken token)
    {
        if (token.IsCancellationRequested || aiCancellation?.IsCancellationRequested == true ||
            !IsCurrentAiEditorProject(request.Project, generation))
        {
            return false;
        }
        if (AgentAccessService.Allows(agentAccessMode, request) &&
            agentAccessBinding != null && agentAccessBinding == AgentAccessService.ProjectBinding(request.Project))
        {
            SetAiActivityStatus($"{(agentAccessMode == AgentAccessMode.FullAccess ? "完全访问" : "全面授权")} · 正在执行 {request.Tool}…");
            Log($"AI 自动授权 [{agentAccessMode}] {request.Tool} / {request.Permission} · {request.Project}");
            return true;
        }
        // 工具传入的令牌可能只覆盖工具本身。停止对话或退出工程也必须能撤下等待中的卡片。
        aiApprovalLifetime ??= new();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            token, aiApprovalLifetime.Token, aiCancellation?.Token ?? CancellationToken.None);
        aiApprovalPresenter ??= new(this, AiTranscriptItems, AiTranscript,
            () => AiSidebar.Visibility == Visibility.Visible ? Task.CompletedTask : ShowAiSidebarAsync(),
            IsCurrentAiEditorProject, () => closing || closed,
            SetAiActivityStatus, message => AiStatus.Text = message, UpdateAiEmptyHint);
        return await aiApprovalPresenter.RequestAsync(request, generation, linked.Token);
    }
}
