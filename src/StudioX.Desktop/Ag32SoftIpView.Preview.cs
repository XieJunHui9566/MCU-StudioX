namespace StudioX.Desktop;

using System.Windows;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;

public partial class Ag32SoftIpView
{
    private readonly SemaphoreSlim previewGate = new(1, 1);
    private CancellationTokenSource? pendingPreview;
    private Ag32SoftIpPreview? currentPreview;
    internal Task PreviewReady { get; private set; } = Task.CompletedTask;

    internal void CancelPreview()
    {
        pendingPreview?.Cancel();
        pendingPreview = null;
    }

    private void QueuePreview(bool editing)
    {
        CancelPreview();
        currentPreview = null;
        Apply.IsEnabled = RunSelfTest.IsEnabled = false;
        BudgetPanel.Visibility = Visibility.Collapsed;
        Header.Text = Verilog.Text = Manifest.Text = RegisterView.Text = "";
        Report("正在检查端口、地址和资源…");
        var request = pendingPreview = new();
        PreviewReady = BuildPreviewAsync(request, editing);
    }

    private async Task BuildPreviewAsync(CancellationTokenSource request, bool editing)
    {
        // 编辑路径只替换数组和记录，不在原对象上写入。旧任务只能读取自己的快照。
        var draft = blocks;
        var wiring = links;
        var token = request.Token;
        try
        {
            if (editing)
            {
                await Task.Delay(120, token);
                token.ThrowIfCancellationRequested();
                DrawRows();
            }
            // 生成器本身不接受取消。同页最多运行一次，等待中的中间草稿可直接撤销。
            await previewGate.WaitAsync(token);
            Ag32SoftIpPreview result;
            try
            {
                result = await Task.Run(() => Ag32PinPlanningService.PreviewSoftIp(snapshot, wiring, draft), token);
            }
            finally
            {
                previewGate.Release();
            }
            if (pendingPreview != request)
            {
                return;
            }
            currentPreview = result;
            ShowPreview(result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (pendingPreview == request)

            {
                Report(ex is StudioXException ? ex.Message : ex.ToString(), true);
            }
        }
        finally
        {
            if (pendingPreview == request)
            {
                pendingPreview = null;
            }
            request.Dispose();
        }
    }
}
