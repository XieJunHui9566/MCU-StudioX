namespace StudioX.Desktop;

using System.Windows.Controls;
using Microsoft.Win32;

public partial class MainWindow
{
    private BuildHistoryView? buildHistoryView;
    private TabItem? buildHistoryTab;
    private void ResetBuildHistory()
    {
        buildHistoryView?.SetSnapshots([]);
        if (buildHistoryTab != null)
        {
            buildHistoryTab.Visibility = System.Windows.Visibility.Collapsed;
        }
    }

    private Task ShowBuildHistoryAsync() => RunAsync(async token =>
    {
        if (buildHistoryTab is null)
        {
            buildHistoryView = new()
            {
                Requested = RunBuildHistoryAsync
            };
            buildHistoryTab = AddToolTab("构建历史与对比", buildHistoryView);
        }
        ShowDocument(buildHistoryTab);
        await RefreshBuildHistoryAsync(buildHistoryView!, RequireProject(), false, token);
    });

    private async Task RefreshBuildHistoryAsync(BuildHistoryView view, string directory, bool capture, CancellationToken token)
    {
        view.SetBusy(true);
        try
        {
            if (capture)
            {
                await services.BuildHistory.CaptureAsync(directory, token: token);
            }
            var summaries = await services.BuildHistory.SummariesAsync(directory, token);
            token.ThrowIfCancellationRequested();
            if (!closing && projectDirectory == directory && buildHistoryTab?.Visibility == System.Windows.Visibility.Visible)

            {
                view.SetSnapshots(summaries);
            }
        }
        finally
        {
            view.SetBusy(false);
        }
    }

    private Task RunBuildHistoryAsync(string action) => RunAsync(async token =>
    {
        var directory = RequireProject();
        var view = buildHistoryView!;
        if (action is "refresh" or "capture")
        {
            await RefreshBuildHistoryAsync(view, directory, action == "capture", token);
            return;
        }
        view.SetBusy(true);
        try
        {
            if (view.Before is not { } first || view.After is not { } second || first.Id == second.Id)
            {
                return;
            }
            Status.Text = "正在读取所选构建快照…";
            var (before, after) = await services.BuildHistory.SelectAsync(directory, first, second, token);
            token.ThrowIfCancellationRequested();
            if (closing || projectDirectory != directory || view.Before != first || view.After != second)
            {
                return;
            }
            if (action == "compare")
            {
                await view.CompareAsync(before, after, token);
                Status.Text = $"已比较 {view.ComparisonCount} 项。";
            }
            else if (action == "export")
            {
                var dialog = new SaveFileDialog { Filter = "构建对比|*.json", FileName = "studiox-build-comparison.json" };
                if (dialog.ShowDialog(this) != true)
                {
                    Status.Text = "已取消导出。";
                    return;
                }
                await services.BuildHistory.ExportAsync(before, after, dialog.FileName, token);
                Status.Text = "构建对比已导出。";
            }
        }
        finally
        {
            view.SetBusy(false);
        }
    });
}
