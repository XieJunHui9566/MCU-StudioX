namespace StudioX.Desktop;

using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using StudioX.Application.Output;

public partial class MainWindow
{
    private readonly Stopwatch buildOutputClock = new();
    private readonly DispatcherTimer buildOutputTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool buildOutputActive;
    private string buildOutputPhase = "";
    private string buildOutputState = "就绪";
    private OutputMeasurement? buildOutputMeasurement;
    private DateTime buildOutputTimestamp;
    private int buildOutputFrame;
    private void InitializeBuildOutput()
    {
        buildOutputTimer.Tick += (_, _) =>
        {
            if (buildOutputActive)
            {
                buildOutputFrame++;
                RenderBuildProgress();
            }
        };
        Closed += (_, _) => buildOutputTimer.Stop();
    }
    private void BeginBuildOutput(string phase = "工程检查", string state = "构建中", bool compiling = false)
    {
        BuildLog.CommitProgress();
        buildOutputActive = true;
        buildOutputPhase = "";
        buildOutputMeasurement = null;
        buildOutputState = state;
        BuildProgressPanel.Visibility = compiling ? Visibility.Visible : Visibility.Collapsed;
        buildOutputFrame = 0;
        buildOutputClock.Restart();
        buildOutputTimer.Start();
        ReportBuildActivity(phase);
    }
    private void ReportBuildActivity(string text, OutputMeasurement? measurement = null)
    {
        if (!buildOutputActive)
        {
            return;
        }
        var phase = TerminalProgressFormatter.Phase(text);
        if (phase != buildOutputPhase)
        {
            // 无计数的准备步骤复用活动行，避免健康检查的每个小步骤再刷一行。
            if (buildOutputMeasurement is not null)
            {
                RenderBuildProgress("阶段");
                BuildLog.CommitProgress();
            }
            buildOutputTimestamp = DateTime.Now;
            buildOutputPhase = phase;
        }
        UpdateBuildMeasurement(measurement ?? BuildOutputParser.Measure(text));
    }
    private void ReportBuildToolLine(string text)
    {
        if (!buildOutputActive)
        {
            return;
        }
        if (BuildOutputParser.Stage(text) is { } phase)
        {
            ReportBuildActivity(phase, BuildOutputParser.Measure(text));
            return;
        }
        if (BuildOutputParser.Measure(text) is { } measurement)
        {
            UpdateBuildMeasurement(measurement);
        }
    }
    private void UpdateBuildMeasurement(OutputMeasurement? measurement)
    {
        buildOutputMeasurement = measurement;
        // 状态栏和日志共享阶段计数。工具没有报告总量时只显示活动，不沿用上一个阶段的比例。
        if (BuildProgressPanel.Visibility == Visibility.Visible)
        {
            BuildProgress.IsIndeterminate = measurement is null;
            BuildProgress.Value = measurement?.Percent ?? 0;
            BuildProgressLabel.Text = measurement is not null ? $"{measurement.Percent:0}%"
                : buildOutputState == "构建中" ? "编译中" : buildOutputState;
            BuildProgressPanel.ToolTip = measurement is null ? buildOutputPhase : $"{buildOutputPhase} · {measurement.Detail}";
            Status.Text = buildOutputPhase;
        }
        RenderBuildProgress();
    }
    private void RenderBuildProgress(string state = "进度")
    {
        BuildLog.UpdateProgress($"[{buildOutputTimestamp:HH:mm:ss}] " + TerminalProgressFormatter.Render(
            buildOutputPhase, buildOutputMeasurement, buildOutputClock.Elapsed, buildOutputFrame, state));
    }
    private void FinishBuildOutput(string message, bool? success)
    {
        buildOutputActive = false;
        buildOutputTimer.Stop();
        buildOutputClock.Stop();
        if (BuildProgressPanel.Visibility == Visibility.Visible)
        {
            BuildProgressPanel.Visibility = Visibility.Collapsed;
            BuildProgress.IsIndeterminate = false;
            BuildProgress.Value = 0;
            Status.Text = message;
        }
        buildOutputPhase = message;
        buildOutputState = success switch
        {
            true => "成功",
            false => "失败",
            null => "取消"
        };
        // 最终状态取实际报告；不把任务计数包装成整个构建的 100%。
        BuildLog.UpdateProgress($"[{DateTime.Now:HH:mm:ss}] [{buildOutputState}] {message} · 耗时 {buildOutputClock.Elapsed:hh\\:mm\\:ss}");
        BuildLog.CommitProgress();
    }
}
