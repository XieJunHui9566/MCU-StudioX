namespace StudioX.Desktop;

using System.Windows;
using Microsoft.Win32;
using StudioX.Application;
using StudioX.Application.Editing;
using StudioX.Engine;

public partial class MainWindow
{
    private async Task<string?> ProtectCubeMxSourceAsync(string directory, SourceDocument source, string reason, CancellationToken token)
    {
        if (currentProjectManifest?.Kind != ProjectKind.CubeMx || !CubeMxSourceProtection.IsGeneratedSource(source))
        {
            return null;
        }
        try
        {
            var warning = await CubeMxSourceProtection.CaptureAsync(services.LocalHistory, directory, source, reason, token);
            if (warning is not null)
            {
                Log(warning);
            }
            return warning;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var message = $"CubeMX 本地历史未能记录 {source.RelativePath}，请先备份工程。{error.Message}";
            Log(message);
            return message;
        }
    }

    private async void OpenCubeMx_Click(object sender, RoutedEventArgs e)
    {
        if (!OpenCubeMxButton.IsEnabled || currentProjectManifest is not { Kind: ProjectKind.CubeMx, CubeMx: { } settings } project)

        {
            return;
        }

        await RunAsync(async token =>
        {
            var root = RequireProject();
            var launcher = new CubeMxLauncher(services.DataDirectory);
            Status.Text = "正在查找 STM32CubeMX…";
            var executable = await launcher.FindAsync(token);
            var remember = executable is null;
            if (executable is null)
            {
                var dialog = new OpenFileDialog
                {
                    Title = "未检测到 STM32CubeMX，请选择已安装的 STM32CubeMX.exe",
                    Filter = "STM32CubeMX|STM32CubeMX.exe",
                    FileName = CubeMxLauncher.ExecutableName,
                    CheckFileExists = true
                };
                if (dialog.ShowDialog(this) != true)
                {
                    Status.Text = "已取消打开 STM32CubeMX。";
                    return;
                }
                executable = dialog.FileName;
            }
            if (editorDocuments.Any(document => document.IsDirty))
            {
                if (MessageBox.Show(this, "CubeMX 重新生成代码时可能覆盖工程文件。保存所有修改后继续打开？",
                    "打开 STM32CubeMX", MessageBoxButton.OKCancel, MessageBoxImage.Question,
                    MessageBoxResult.Cancel) != MessageBoxResult.OK)
                {
                    Status.Text = "已取消打开 STM32CubeMX，保留未保存的修改。";
                    return;
                }
                await SaveAllSourcesAsync(root, token);
            }
            if (closing || projectDirectory != root || currentProjectManifest != project || services.Debugger.IsActive ||
                editorDocuments.Any(document => document.IsDirty))
            {
                Status.Text = "工程状态已改变，请确认修改已保存后重试。";
                return;
            }
            await launcher.OpenAsync(root, project, executable, remember, token);
            Status.Text = $"已请求 STM32CubeMX 打开 {settings.IocFile}。生成代码前请确认已启用 Keep User Code。";
        });
    }

    private async void ImportCubeMx_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择 CubeMX CMake 工程根目录（包含 .ioc 和 CMakeLists.txt）" };
        if (dialog.ShowDialog(this) == true)
        {
            await RunAsync(token => ImportCubeMxAsync(dialog.FolderName, token));
        }
    }
    public Task ShowCubeMxImportAsync(string? directory = null) => RunAsync(async token =>
    {
        if (directory is null)
        {
            var picker = new OpenFolderDialog { Title = "选择 CubeMX CMake 工程根目录" };
            if (picker.ShowDialog(this) != true)
            {
                return;
            }
            directory = picker.FolderName;
        }
        await ImportCubeMxAsync(directory, token);
    });
    private async Task ImportCubeMxAsync(string directory, CancellationToken token)
    {
        var previous = File.Exists(Path.Combine(directory, ".studiox/project.json"))
            ? await ProjectService.ReadForInspectionAsync(directory, token) : null;
        if (previous is { Kind: not ProjectKind.CubeMx })
        {
            await OpenProjectAsync(directory, token);
            return;
        }
        Status.Text = "正在识别 CubeMX 工程与 CMake 预设…";
        var progress = new Progress<string>(text => Status.Text = text);
        var inspection = await services.CubeMx.InspectAsync(directory, token, progress);
        var dialog = new CubeMxImportWindow(inspection, previous) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            Status.Text = "已取消导入";
            return;
        }
        if (!await CloseProjectAsync(token))
        {
            return;
        }
        await services.CubeMx.ApplyInspectionAsync(inspection, previous, dialog.ConfigurePreset, dialog.BuildType, token, progress);
        await OpenProjectAsync(directory, token);
    }
    private async Task<bool> ConfigureCubeMxAsync(string directory, CancellationToken token)
    {
        Status.Text = "正在配置 CubeMX 工程…";
        var report = await ConfigureWithOutputAsync(directory, token);
        return report.Success;
    }
}
