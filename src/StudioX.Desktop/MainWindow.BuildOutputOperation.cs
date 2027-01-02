namespace StudioX.Desktop;

using StudioX.Engine;

public partial class MainWindow
{
    /// <summary>独立配置、映射、仿真和验证副本也使用同一输出生命周期。</summary>
    private async Task<T> RunBuildOutputOperationAsync<T>(string phase,
        Func<IProgress<string>, IProgress<string>, Task<T>> operation,
        Func<T, bool?> outcome, Func<T, string> summary, CancellationToken token, bool compiling = false, string state = "构建中")
    {
        ShowBottom(0);
        BuildLog.Clear();
        BeginBuildOutput(phase, state, compiling);
        try
        {
            var report = await StreamBuildOutputAsync(operation);
            var message = summary(report);
            Log(message);
            FinishBuildOutput(message, outcome(report));
            return report;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Log(phase + "已取消");
            FinishBuildOutput(phase + "已取消", null);
            throw;
        }
        catch (Exception)
        {
            FinishBuildOutput(phase + "失败，原始诊断见下方输出", false);
            // 外层 RunAsync 保留完整异常；此处只负责结束显示状态。
            throw;
        }
    }

    private Task<BuildReport> ConfigureWithOutputAsync(string directory, CancellationToken token, bool forEditor = false) =>
        RunBuildOutputOperationAsync("CMake 配置", (progress, output) => forEditor
                ? services.Builds.ConfigureForEditorAsync(directory, progress, token, output)
                : services.Builds.ConfigureAsync(directory, progress, token, output),
            report => report.Success, report => forEditor && report.Success && report.ExitCode is null
                ? report.Log
                : $"CMake 配置{(report.Success ? "成功" : "失败")}，退出代码：{report.ExitCode?.ToString() ?? "不可用"}", token);
}
