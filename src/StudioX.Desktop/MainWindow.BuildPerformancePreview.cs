namespace StudioX.Desktop;

using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Engine;

public partial class MainWindow
{
    /// <summary>隔离窗口内用单个超大回调模拟工具输出，检查等待输入、保序和对比页。</summary>
    internal async Task RenderBuildPerformancePreviewAsync(string directory)
    {
        List<string> checks = [];
        void Check(bool valid, string label)
        {
            if (!valid)
            {
                throw new InvalidOperationException(label);
            }
            checks.Add(label);
        }
        async Task Layout()
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            UpdateLayout();
        }
        Width = 1340;
        Height = 880;
        ShowBottom(0);
        BottomRow.Height = new GridLength(250);
        BuildLog.Clear();
        BeginBuildOutput();
        await Layout();
        var burst = string.Concat(Enumerable.Range(0, 30000).Select(index => $"module_{index:D5}.o: compiling object file in project\r\n"));
        long started = 0;
        double? delay = null;
        bool interrupted = false;
        void Probe(object? sender, EventArgs args)
        {
            BuildLog.TextChanged -= Probe;
            started = Stopwatch.GetTimestamp();
            _ = Dispatcher.InvokeAsync(() =>
            {
                delay = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                interrupted = !BuildLog.Text.Contains("module_29999.o");
            }, DispatcherPriority.Input);
        }
        BuildLog.TextChanged += Probe;
        var clock = Stopwatch.StartNew();
        await StreamBuildOutputAsync(async (activity, output) =>
        {
            await Task.Run(() =>
            {
                output.Report(burst + "main.c:8: warn");
                output.Report("ing: retained\r");
                output.Report("\nfinal partial");
            });
            return true;
        });
        var duration = clock.Elapsed.TotalMilliseconds;
        FinishBuildOutput("编译完成", true);
        await Layout();
        var text = BuildLog.Text;
        Check(text.Contains("较早日志已截断") && !text.Contains("module_00000.o") && text.Length <= 501000,
            "长日志按显示上限淘汰较早行");
        var end = text.IndexOf("module_29999.o", StringComparison.Ordinal);
        var warning = text.IndexOf("main.c:8: warning: retained", StringComparison.Ordinal);
        var partial = text.IndexOf("final partial", StringComparison.Ordinal);
        Check(end >= 0 && warning > end && partial > warning && text.LastIndexOf("编译完成", StringComparison.Ordinal) > partial,
            "大回调、跨块 CRLF、无换行尾部和最终状态依次显示");
        BuildLog.ScrollToVerticalOffset(30);
        await Layout();
        var offset = BuildLog.VerticalOffset;
        BuildLog.Select(400, 10);
        var selected = BuildLog.SelectedText;
        Log("reading while new output arrives");
        await Layout();
        var reading = Math.Abs(BuildLog.VerticalOffset - offset) < 10 && BuildLog.SelectedText == selected;
        BuildLog.Select(0, 0);
        BuildLog.ScrollToVerticalOffset(40);
        await Layout();
        var readingOffset = BuildLog.VerticalOffset;
        Log("keep reading previous diagnostic");
        await Layout();
        var scrolled = Math.Abs(BuildLog.VerticalOffset - readingOffset) < 10;
        await File.WriteAllTextAsync(Path.Combine(directory, "output.txt"),
            $"input delay = {delay:F2} ms, elapsed = {duration:F2} ms, interleaved = {interrupted}, reading = {reading}, scrolled = {scrolled}");
        Check(interrupted && delay != null, "单次大回调尚未结束即可处理输入");
        Check(reading && scrolled, "日志追加保留选区和上翻后的阅读位置");
        BuildLog.ScrollToEnd();
        await Layout();
        Log("follow new output again");
        await Layout();
        Check(BuildLog.FollowingTail, "回到底部后继续跟随日志");
        Render(this, Path.Combine(directory, "output.png"));
        BuildLog.Clear();
        var project = new ProjectManifest(1, "中文测量工程", "sample", "1", "", "STM32F407ZG", "hal", "arm.gnu", "1.0.0", "gcc");
        var symbols = Enumerable.Range(0, 10000).Select(i => new BuildContribution("text", $"method_{i}", $"src/module_{i%100}.o", i + 1)).ToArray();
        var before = new BuildHistorySnapshot("old", DateTimeOffset.UtcNow.AddMinutes(-1), new(project, "ABCD1234", "image", symbols, []),
            new([new("firmware", "Debug", DateTime.UtcNow, [new("FLASH", 0, 1024, 40)])], "fixture"), 1.2);
        var after = before with
        {
            Id = "new",
            RecordedAtUtc = DateTimeOffset.UtcNow,
            Details = before.Details with
            {
                SourceStamp = "4321DCBA",
                Contributions = symbols[..^1]
            },
            BuildSeconds = 1.5
        };
        buildHistoryView = new();
        buildHistoryTab = AddToolTab("构建历史与对比", buildHistoryView);
        ShowDocument(buildHistoryTab);
        buildHistoryView.SetSnapshots([BuildHistorySummary.From(before), BuildHistorySummary.From(after)]);
        await buildHistoryView.CompareAsync(before, after, default);
        await Layout();
        Check(buildHistoryView.ComparisonCount == 10101, "完整展示一万个符号与文件和区域变化");
        Render(this, Path.Combine(directory, "history.png"));
        ApplyTheme(ThemeService.Light);
        ApplyTypography(new(FontSize: 24));
        Width = MinWidth;
        Height = MinHeight;
        await Layout();
        Render(this, Path.Combine(directory, "history-narrow.png"));
        await CloseWorkspaceTabAsync(buildHistoryTab);
        Check(buildHistoryView.ComparisonCount == 0 && buildHistoryView.Before == null &&
            buildHistoryTab.Visibility == Visibility.Collapsed, "关闭构建历史标签后释放对比表");
        ShowDocument(buildHistoryTab);
        buildHistoryView.SetSnapshots([BuildHistorySummary.From(before), BuildHistorySummary.From(after)]);
        ResetBuildHistory();
        Check(buildHistoryView.Before == null && buildHistoryView.After == null && buildHistoryView.ComparisonCount == 0 &&
            buildHistoryTab.Visibility == Visibility.Collapsed, "切换工程后清除历史选择和旧比较");
        await File.WriteAllLinesAsync(Path.Combine(directory, "result.txt"), checks);
    }
}
