namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Application.Updates;

public partial class MainWindow
{
    /// <summary>用内存样例检查真实页面，不创建更新服务，不连接更新源或启动更新程序。</summary>
    internal async Task RenderIdeUpdatePreviewAsync(string directory)
    {
        var checks = new List<string>();
        void Check(bool ok, string label)
        {
            if (!ok)
            {
                throw new InvalidOperationException(label);
            }
            checks.Add(label);
        }
        async Task Capture(string name)
        {
            RefreshIdeUpdatePage();
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            Render(this, Path.Combine(directory, name + ".png"));
        }

        Check(!ideUpdatesEnabled && !App.IsInteractiveLaunch(["--preview-ide-update", directory])
            && !App.IsInteractiveLaunch(["--smoke", directory]) && !App.IsInteractiveLaunch(["--acceptance-workbench", "a", "b"])
            && !App.IsInteractiveLaunch(["--show-debug-demo", "a"]) && App.IsInteractiveLaunch([])
            && App.IsInteractiveLaunch(["--open", "工程"]), "automatic checks limited to interactive launches");
        Check(HelpRootMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "检查 IDE 更新…")),
            "help menu exposes IDE updates");
        var view = OpenIdeUpdatePage();
        await ShowIdeUpdatesAsync();
        Check(ideUpdateTab!.IsSelected && ideUpdateTab.Content == view && ideUpdates == null,
            "reuses the central tab and makes no live check");

        ApplyTheme(ThemeService.Dark);
        var offer = new IdeUpdateOffer(12, 20971520, "改善大型工程的打开速度，修复编辑器中的显示问题。");
        var state = new IdeUpdateState(ProductInfo.Version, 3, true, false, DateTimeOffset.Now,
            "离线示例 · 有可用更新。", "本机修订 3 已安装。", offer, false);
        ideUpdateState = state;
        await Capture("available");
        Check(view.Installed.Text.Contains("本机修订 3", StringComparison.Ordinal)
            && view.Offer.Text.Contains("在线修订 12", StringComparison.Ordinal)
            && Equals(view.GetUpdate.Content, "后台下载") && IdeUpdateNotice.IsVisible, "separate installed and published revisions");

        ApplyTheme(ThemeService.Light);
        ideCanCancel = true;
        ideUpdateProgress = new("离线示例 · 正在下载更新补丁…", offer.Size / 2, offer.Size);
        await Capture("downloading");
        Check(view.Cancel.IsVisible && view.Transfer.Value * 2 == view.Transfer.Maximum
            && !view.CheckNow.IsEnabled && !view.GetUpdate.IsEnabled && !view.AutoCheck.IsEnabled, "download progress and cancel");

        ideCanCancel = false;
        ideUpdateProgress = null;
        ideUpdateState = state with
        {
            Offer = null,
            AutoCheck = false,
            LastResult = "更新失败，已恢复原版本。"
        };
        ideUpdateFailed = true;
        ideUpdateMessage = "离线示例 · 暂时无法连接更新源，请稍后重试。";
        await Capture("offline");
        Check(!view.GetUpdate.IsVisible && !view.AutoDownload.IsEnabled && view.Previous.Text.Contains("已恢复", StringComparison.Ordinal)
            && view.CheckNow.IsEnabled, "failure result and offline retry");

        ApplyTheme(ThemeService.Dark with
        {
            Id = "studiox.update.test",
            Colors = new(ThemeService.Dark.Colors)
            {
                ["Accent"] = "#B8E986",
                ["OnAccent"] = "#163020"
            }
        });
        ApplyTypography(typographySettings with
        {
            FontSize = 24
        });
        ideUpdateState = state with
        {
            Ready = true,
            AutoDownload = true,
            Message = "离线示例 · 更新已下载，可以重启安装。"
        };
        ideUpdateFailed = false;
        ideUpdateMessage = null;
        await Capture("ready-large");
        Check(Equals(view.GetUpdate.Content, "重启并更新") && view.GetUpdate.IsEnabled
            && view.Cancel.Visibility == Visibility.Collapsed && view.AutoDownload.IsChecked == true, "restart action and large typography");
        var busy = projectActionsBusy;
        projectActionsBusy = true;
        try
        {
            await RequestIdeRestartAsync();
            Check(!ideRestartRequested && !ideRestartOnExit && view.Message.Text.Contains("暂时无法重启", StringComparison.Ordinal),
                "busy workbench rejects restart before preparation");
        }
        finally
        {
            projectActionsBusy = busy;
        }
        static void Veto(object? sender, System.ComponentModel.CancelEventArgs e) => e.Cancel = true;
        Closing += Veto;
        try
        {
            CloseForIdeRestart();
        }
        finally
        {
            Closing -= Veto;
        }
        Check(!closing && !closed && !ideRestartRequested && !ideRestartOnExit
            && view.Message.Text.Contains("已取消重启", StringComparison.Ordinal), "vetoed close consumes the one-shot restart request");
        // 内联草稿确认与同步 Closing 否决走不同的路径。验证异步取消后再普通退出也没有遗留请求。
        var draft = new Ag32InterconnectView(InterconnectSample(), (_, _) => throw new InvalidOperationException("No writes"));
        ShowInterconnectDocument(draft);
        draft.PortName.Text = "unsaved";
        ShowDocument(ideUpdateTab!);
        try
        {
            CloseForIdeRestart();
            Check(closing && draft.ExitNotice.Visibility == Visibility.Visible && !ideRestartOnExit,
                "restart waits for the existing graphical draft prompt");
            draft.KeepEditing.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            Check(!closing && !closed && !ideRestartRequested && !ideRestartOnExit && draft.HasDraft,
                "asynchronous draft refusal retains the draft and cancels restart");
        }
        finally
        {
            CloseAg32Tab(Ag32InterconnectTab);
        }
        Check(ideUpdates == null, "offline preview did not instantiate the update service");
        await File.WriteAllLinesAsync(Path.Combine(directory, "result.txt"), checks);
    }
}
