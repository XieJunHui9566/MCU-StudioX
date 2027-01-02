namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using StudioX.Application.Updates;

public partial class MainWindow
{
    private enum IdeUpdateAction
    {
        Automatic, Check, Save, Download, Prepare
    }
    private IdeUpdateService? ideUpdates;
    private IdeUpdateState? ideUpdateState;
    private IdeUpdateProgress? ideUpdateProgress;
    private CancellationTokenSource? ideUpdateCancellation;
    private Task<bool> ideUpdateTask = Task.FromResult(false);
    private IdeUpdateView? ideUpdateView;
    private TabItem? ideUpdateTab;
    private bool ideUpdatesEnabled, ideRestartRequested, ideRestartOnExit;
    private bool ideCanCancel, ideUpdateFailed;
    private string? ideUpdateMessage;

    internal void StartIdeUpdateChecks()
    {
        if (ideUpdatesEnabled || closing || closed)
        {
            return;
        }
        ideUpdatesEnabled = true;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
        timer.Tick += async (_, _) =>
        {
            timer.Interval = TimeSpan.FromHours(6);
            await RunIdeUpdateAsync(IdeUpdateAction.Automatic);
        };
        Closed += (_, _) =>
        {
            timer.Stop();
            try
            {
                // 只在窗口实际关闭后交接。准备更新本身、保存失败或取消退出都不能启动更新进程。
                if (ideRestartOnExit)
                {
                    ideUpdates!.StartRestart();
                }
            }
            catch (Exception error)
            {
                MessageBox.Show($"更新程序未能启动，请重新打开 MCU StudioX 后再试。\n\n{error.Message}",
                    "IDE 更新", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                ideUpdates?.Dispose();
            }
        };
        timer.Start();
    }

    private IdeUpdateView OpenIdeUpdatePage()
    {
        if (ideUpdateView is null)
        {
            var view = ideUpdateView = new IdeUpdateView();
            ideUpdateTab = AddToolTab("IDE 更新", view);
            view.CheckNow.Click += async (_, _) => await RunIdeUpdateAsync(IdeUpdateAction.Check);
            view.GetUpdate.Click += async (_, _) =>
            {
                if (ideUpdateState?.Ready == true)
                {
                    await RequestIdeRestartAsync();
                }
                else
                {
                    await RunIdeUpdateAsync(IdeUpdateAction.Download);
                }
            };
            view.Cancel.Click += (_, _) =>
            {
                if (!ideCanCancel)
                {
                    return;
                }
                ideCanCancel = false;
                ideUpdateProgress = new("正在取消…", 0, 0);
                ideUpdateCancellation?.Cancel();
                RefreshIdeUpdatePage();
            };
            view.AutoCheck.Click += async (_, _) => await RunIdeUpdateAsync(IdeUpdateAction.Save);
            view.AutoDownload.Click += async (_, _) => await RunIdeUpdateAsync(IdeUpdateAction.Save);
        }
        ShowDocument(ideUpdateTab!);
        RefreshIdeUpdatePage();
        return ideUpdateView;
    }

    private async Task ShowIdeUpdatesAsync()
    {
        OpenIdeUpdatePage();
        await RunIdeUpdateAsync(IdeUpdateAction.Check);
    }

    private void IdeUpdateNotice_Click(object sender, RoutedEventArgs e) => OpenIdeUpdatePage();

    private void RefreshIdeUpdatePage()
    {
        ideUpdateView?.ShowState(ideUpdateState, ideUpdateProgress, ideCanCancel, ideUpdateMessage, ideUpdateFailed);
        var label = ideUpdateState switch
        {
            { Ready: true } => "更新已就绪",
            { Offer: not null } => "有可用更新",
            { LastResult.Length: > 0 } when ideUpdateView is null => "查看更新结果",
            _ => null
        };
        IdeUpdateNotice.Content = label;
        IdeUpdateNotice.ToolTip = ideUpdateState?.Offer == null ? ideUpdateState?.LastResult : ideUpdateState.Message;
        IdeUpdateNotice.Visibility = label == null ? Visibility.Collapsed : Visibility.Visible;
        StatusProductVersion.Visibility = label == null ? Visibility.Visible : Visibility.Collapsed;
    }

    // 更新与工程命令使用独立的忙碌状态，切换或关闭标签不会打断下载。
    private Task<bool> RunIdeUpdateAsync(IdeUpdateAction action)
    {
        if (!ideUpdatesEnabled || closing || closed || !ideUpdateTask.IsCompleted)
        {
            return Task.FromResult(false);
        }
        return ideUpdateTask = RunIdeUpdateCoreAsync(action);
    }

    private async Task<bool> RunIdeUpdateCoreAsync(IdeUpdateAction action)
    {
        using var request = ideUpdateCancellation = new CancellationTokenSource();
        var token = request.Token;
        var autoCheck = ideUpdateView?.AutoCheck.IsChecked == true;
        var autoDownload = autoCheck && ideUpdateView?.AutoDownload.IsChecked == true;
        ideCanCancel = action != IdeUpdateAction.Save;
        ideUpdateFailed = false;
        ideUpdateMessage = null;
        ideUpdateProgress = new(action switch
        {
            IdeUpdateAction.Save => "正在保存设置…",
            IdeUpdateAction.Download => "正在准备下载…",
            IdeUpdateAction.Prepare => "正在核对更新文件…",
            _ => "正在检查更新…"
        }, 0, 0);
        RefreshIdeUpdatePage();
        var progress = new Progress<IdeUpdateProgress>(item =>
        {
            if (request != ideUpdateCancellation || token.IsCancellationRequested || closed)
            {
                return;
            }
            ideUpdateProgress = item;
            ideUpdateView?.Report(item);
        });
        try
        {
            var service = ideUpdates ??= new IdeUpdateService(services.DataDirectory);
            if (ideUpdateState == null)
            {
                ideUpdateState = await service.LoadAsync(token);
                RefreshIdeUpdatePage();
            }
            token.ThrowIfCancellationRequested();
            switch (action)
            {
                case IdeUpdateAction.Save:
                    ideUpdateState = await service.SaveOptionsAsync(autoCheck, autoDownload, token);
                    break;
                case IdeUpdateAction.Download:
                    ideUpdateState = await service.DownloadAsync(progress, token);
                    break;
                case IdeUpdateAction.Prepare:
                    await service.PrepareRestartAsync(token);
                    break;
                default:
                    ideUpdateState = await service.CheckAsync(action == IdeUpdateAction.Automatic, progress, token);
                    break;
            }
            token.ThrowIfCancellationRequested();
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ideUpdateMessage = "操作已取消。";
        }
        catch (Exception error)
        {
            ideUpdateFailed = true;
            ideUpdateMessage = error.Message;
            if (action == IdeUpdateAction.Automatic)
            {
                System.Diagnostics.Trace.WriteLine(error);
            }
            else
            {
                Log("IDE 更新：" + error);
            }
            // 目录可能已校验并保存，之后自动下载才失败。重读本地状态，允许手动重试或安装已校验的缓存。
            if (!closing && ideUpdateState != null && ideUpdates != null)
            {
                try
                {
                    ideUpdateState = await ideUpdates.LoadAsync(token);
                }
                catch (Exception reloadError)
                {
                    System.Diagnostics.Trace.WriteLine(reloadError);
                }
            }
        }
        finally
        {
            ideUpdateCancellation = null;
            ideCanCancel = false;
            ideUpdateProgress = null;
            RefreshIdeUpdatePage();
        }
        return false;
    }

    private bool IdeRestartAllowed()
    {
        if (closing || closed)
        {
            return false;
        }
        var reason = services.Debugger.IsActive ? "请先停止调试。"
            : projectActionsBusy || !pendingOperation.IsCompleted || GitGraph.IsMutating || InterconnectDocument is { Busy: true }
                || !pluginInvocationTask.IsCompleted ? "请等待当前工程操作完成。"
            : aiCancellation != null || aiConversationOperationBusy ? "请等待 Agent 完成当前任务。"
            : MicroPythonPanel.IsBusy || services.MicroPython.IsConnected || services.Serial.Status.Connected
                || services.SerialPlot.Snapshot().Connected ? "请先停止设备会话并断开连接。"
            : null;
        if (reason == null)
        {
            return true;
        }
        ideUpdateMessage = "暂时无法重启。" + reason;
        RefreshIdeUpdatePage();
        return false;
    }

    private async Task RequestIdeRestartAsync()
    {
        if (!ideUpdateTask.IsCompleted || !IdeRestartAllowed())
        {
            return;
        }
        if (!await RunIdeUpdateAsync(IdeUpdateAction.Prepare) || !IdeRestartAllowed())
        {
            ideUpdates?.CancelRestart();
            return;
        }
        CloseForIdeRestart();
    }

    private void CloseForIdeRestart()
    {
        // 只把请求传给本次 OnClosing。异步保存期间用户取消，后续普通关闭不会沿用这次选择。
        ideRestartRequested = true;
        try
        {
            Close();
        }
        finally
        {
            if (ideRestartRequested)
            {
                CancelIdeRestart();
            }
        }
    }

    private void CancelIdeRestart()
    {
        ideRestartRequested = ideRestartOnExit = false;
        ideUpdates?.CancelRestart();
        ideUpdateMessage = "已取消重启。";
        RefreshIdeUpdatePage();
    }
}
