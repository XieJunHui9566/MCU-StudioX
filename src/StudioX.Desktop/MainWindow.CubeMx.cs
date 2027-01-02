namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Rendering;
using Microsoft.Win32;
using StudioX.Application;
using StudioX.Application.Editing;
using StudioX.Foundation;

public partial class MainWindow
{
    private async Task<string?> ProtectCubeMxSourceAsync(string directory, SourceDocument? source, string reason, CancellationToken token)
    {
        if (ProjectConfigurationLauncher.IocFile(currentProjectManifest) is null)
        {
            return null;
        }
        var path = source?.RelativePath ?? currentProjectManifest?.EntryFile ?? CubeMxSourceProtection.MainPath;
        try
        {
            // 恢复时入口标签可能已关闭，或草稿仍以旧文件为基线。备份当前磁盘版本，不把草稿当作已保存内容。
            var warning = await Task.Run(async () =>
            {
                var original = source ?? await services.Files.ReadAsync(directory, path, token);
                return await CubeMxSourceProtection.CaptureAsync(services.LocalHistory, directory, original, reason, token);
            }, token);
            if (warning is not null)
            {
                Log(warning);
            }
            return warning;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var message = $"CubeMX 本地历史未能记录 {path}，请先备份工程。{error.Message}";
            Log(message);
            return message;
        }
    }

    private async void OpenConfiguration_Click(object sender, RoutedEventArgs e)
    {
        if (!OpenConfigurationButton.IsEnabled || currentProjectManifest is not { } project ||
            ProjectConfigurationLauncher.For(project) is not { } launcher)
        {
            return;
        }

        await RunAsync(async token =>
        {
            var root = RequireProject();
            var name = launcher.DisplayName;
            var ioc = ProjectConfigurationLauncher.IocFile(project);
            var file = ioc ?? project.Vendor!.ConfigurationFile;
            Status.Text = $"正在查找 {name}…";
            var executable = await launcher.FindAsync(services.DataDirectory, token);
            var remember = executable is null;
            if (executable is null)
            {
                var dialog = new OpenFileDialog
                {
                    Title = $"未检测到 {name}，请选择已安装的 {launcher.ExecutableName}",
                    Filter = $"{name}|{launcher.ExecutableName}",
                    FileName = launcher.ExecutableName,
                    CheckFileExists = true,
                    RestoreDirectory = true
                };
                if (dialog.ShowDialog(this) != true)
                {
                    Status.Text = $"已取消打开 {name}。";
                    return;
                }
                executable = dialog.FileName;
            }

            bool Changed() => closing || projectDirectory != root || currentProjectManifest != project || services.Debugger.IsActive;
            if (Changed())
            {
                return;
            }
            if (editorDocuments.Any(document => document.IsDirty))
            {
                if (MessageBox.Show(this, $"{name} 重新生成代码时可能覆盖工程文件。保存所有修改后继续打开？",
                    $"打开 {name}", MessageBoxButton.OKCancel, MessageBoxImage.Question,
                    MessageBoxResult.Cancel) != MessageBoxResult.OK)
                {
                    Status.Text = $"已取消打开 {name}，保留未保存的修改。";
                    return;
                }
                await SaveAllSourcesAsync(root, token);
            }
            bool Ready() => !Changed() && !editorDocuments.Any(document => document.IsDirty);
            if (!Ready())
            {
                Status.Text = "工程状态已改变，请先处理未保存的修改或磁盘冲突。";
                return;
            }
            Status.Text = "正在将配置和生成目录的源文件保存到本地历史…";
            var paths = editorDocuments.Select(document => document.Source.RelativePath).ToArray();
            var (count, warning, risk, historyError) = await ConfigurationSourceProtection.CaptureForLaunchAsync(
                services.Files, services.LocalHistory, root, project, paths, token);
            if (historyError != null)
            {
                Log("图形配置前记录本地历史失败。" + historyError);
                var message = $"本地历史未完整保存。{historyError.Message}\n请先备份工程。";
                warning = warning == null ? message : warning + "\n" + message;
            }
            else
            {
                Log($"打开 {name} 前已检查 {count} 个文件的本地历史，可通过「编辑 → 本地历史」查看。");
            }
            if (!Ready())
            {
                return;
            }
            if (warning is not null)
            {
                Log(warning);
            }
            if (risk is not null)
            {
                Log(risk.Warning);
                await HighlightCubeMxRiskAsync(risk, token);
                if (!Ready())
                {
                    return;
                }
                var view = SourceEditor.TextArea.TextView;
                var anchor = view.GetVisualPosition(SourceEditor.TextArea.Caret.Position, VisualYPosition.LineMiddle) - view.ScrollOffset;
                if (!new CubeMxRiskWindow(risk, warning).Confirm(this, view.PointToScreen(anchor)))
                {
                    Status.Text = $"已取消打开 {name}。已定位到 {risk.Location}。";
                    SourceEditor.Focus();
                    return;
                }
            }
            else if (warning is not null && MessageBox.Show(this, warning + "\n仍要打开图形配置吗？", $"打开 {name}",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            {
                Status.Text = $"已取消打开 {name}。";
                return;
            }
            if (!Ready() || !await ProtectGraphicalLaunchAsync(root, token))
            {
                Status.Text = $"已取消打开 {name}。";
                return;
            }
            if (risk is not null && (await services.Files.ReadAsync(root, risk.RelativePath, token)).DiskHash != risk.DiskHash)
            {
                Status.Text = $"确认期间 {risk.RelativePath} 已变化，请重新检查后再打开 {name}。";
                return;
            }
            if (!Ready())
            {
                Status.Text = "工程状态已改变，请确认修改已保存后重试。";
                return;
            }
            await launcher.OpenAsync(services.DataDirectory, root, project, executable, remember, token);
            if (!launcher.OpensFile)
            {
                Log($"在 {name} 工作区打开 {Path.Combine(root, file)}。若尚未导入，请用 File → Import → General → Existing Projects into Workspace 选择 {root}，不要复制工程。");
                Status.Text = $"已请求启动 {name}。请在工作区打开 {file}，首次使用需导入已有工程。";
                return;
            }
            Status.Text = $"已请求 {name} 打开 {file}。" + (ioc is not null
                ? "生成代码前请确认已启用 Keep User Code。" : "请核对用户代码保留区，待生成完成后重新编译。");
        });
    }

    private async Task HighlightCubeMxRiskAsync(CubeMxSourceRisk risk, CancellationToken token)
    {
        var origin = CaptureNavigationPoint();
        await OpenSourceAsync(risk.RelativePath, token);
        // 切换文件后先完成折叠状态恢复，避免后台刷新将风险位置重新折叠。
        if (sourceFolding is not null)
        {
            await sourceFolding.RefreshAsync();
        }
        token.ThrowIfCancellationRequested();
        if (activeEditor is not { IsDirty: false } editor || !IsActiveSourceTab ||
            !editor.Source.RelativePath.Equals(risk.RelativePath, StringComparison.OrdinalIgnoreCase) ||
            editor.Source.DiskHash != risk.DiskHash || risk.LastLine > editor.Buffer.LineCount)

        {
            throw new StudioXException("CUBEMX_CHANGED", "检查期间源码已变化。请先核对编辑器和磁盘内容，再打开 CubeMX。");
        }

        var first = editor.Buffer.GetLineByNumber(risk.FirstLine);
        var last = editor.Buffer.GetLineByNumber(risk.LastLine);
        var text = editor.Buffer.GetText(first);
        var start = first.Offset + text.Length - text.AsSpan().TrimStart().Length;
        var end = last.Offset + editor.Buffer.GetText(last).AsSpan().TrimEnd().Length;
        if (sourceFolding?.Manager is { } manager)
        {
            foreach (var fold in manager.AllFoldings.Where(f => f.IsFolded && f.StartOffset < end && f.EndOffset > start))

            {
                fold.IsFolded = false;
            }
        }
        editorViewRevision++;
        SourceEditor.Select(start, end - start);
        SourceEditor.CaretOffset = start;
        SourceEditor.Focus();
        SourceEditor.UpdateLayout();
        SourceEditor.ScrollTo(risk.FirstLine, start - first.Offset + 1);
        if (origin is not null)
        {
            PushNavigation(navigationBack, origin);
            navigationForward.Clear();
        }
        // 确认框出现前让选区完成一次布局和绘制。
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Loaded, token);
    }

    private async Task<bool> ConfigureImportedAsync(string directory, CancellationToken token)
    {
        Status.Text = "正在配置导入工程…";
        var report = await ConfigureWithOutputAsync(directory, token, forEditor: true);
        if (currentProjectManifest?.Vendor is { StandaloneCMake: true })
        {
            Log($"独立 ARM CMake · {currentProjectManifest.DeviceId} · 可直接编辑根目录 CMakeLists.txt，重新编译后生效。");
        }
        return report.Success;
    }
}
