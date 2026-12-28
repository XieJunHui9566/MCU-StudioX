namespace StudioX.Desktop;

using Microsoft.Win32;
using StudioX.Engine;
using StudioX.Foundation;

public partial class MainWindow
{
    private const string Ag32ConfigurationFilter = "AG32 外设配置 (*.ag32cfg)|*.ag32cfg";

    private async void ExportAg32Configuration_Click(object? sender, EventArgs args) => await RunAsync(async token =>
    {
        var root = RequireProject();
        var view = Ag32PinMapping.Planner;
        await RefreshAg32PinPlanAsync(root, token);
        var snapshot = RequireAg32ConfigurationSnapshot(root);
        var project = currentProjectManifest!;
        var values = view.HasChanges ? ReadAg32PinPlanValues() : Ag32PinPlanValues.FromSnapshot(snapshot);
        var configuration = Ag32ConfigurationFile.Capture(project.Name, snapshot, values);
        var dialog = new SaveFileDialog
        {
            Title = "导出 AG32 外设配置",
            Filter = Ag32ConfigurationFilter,
            DefaultExt = Ag32ConfigurationFile.Extension,
            AddExtension = true,
            FileName = Ag32ConfigurationFile.FileName(project.Name, project.DeviceId),
            InitialDirectory = root
        };
        if (dialog.ShowDialog(this) != true)

        {
            return;
        }

        var relative = Path.GetRelativePath(root, dialog.FileName).Replace('\\', '/');
        if (!Path.IsPathRooted(relative) && !relative.StartsWith("../", StringComparison.Ordinal) &&
            FindEditor(relative)?.IsDirty == true)

        {
            throw new StudioXException("AG32_CONFIG_DIRTY", "导出目标在编辑器中有未保存修改，请保存或选择其它文件名。");
        }
        await configuration.WriteAsync(dialog.FileName, token);
        if (!Path.IsPathRooted(relative) && !relative.StartsWith("../", StringComparison.Ordinal))
        {
            if (FindEditor(relative) is { } editor)

            {
                EditorSynchronizer.Apply(editor, await services.Files.ReadAsync(root, relative, token));
            }
            await RefreshProjectTreeAsync(relative, token: token);
        }
        Status.Text = "已导出 AG32 外设配置 · " + Path.GetFileName(dialog.FileName);
    });

    private async void ImportAg32ConfigurationFile_Click(object? sender, EventArgs args) => await RunAsync(async token =>
    {
        var root = RequireProject();
        var dialog = new OpenFileDialog { Title = "选择 AG32 外设配置", Filter = Ag32ConfigurationFilter, InitialDirectory = root };
        if (dialog.ShowDialog(this) == true)

        {
            await ImportAg32ConfigurationAsync(root, await Ag32ConfigurationFile.ReadAsync(dialog.FileName, token), token);
        }
    });

    private async void ImportAg32ConfigurationProject_Click(object? sender, EventArgs args) => await RunAsync(async token =>
    {
        var root = RequireProject();
        var dialog = new OpenFolderDialog { Title = "选择要复用配置的 AG32 工程目录" };
        if (dialog.ShowDialog(this) != true)

        {
            return;
        }
        if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dialog.FolderName)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase))

        {
            throw new StudioXException("AG32_CONFIG_PROJECT", "请选择另一个 AG32 工程目录。");
        }
        var source = await ReadAg32ConfigurationFromProjectAsync(dialog.FolderName, token);
        await ImportAg32ConfigurationAsync(root, source, token);
    });

    private async Task<Ag32ConfigurationFile> ReadAg32ConfigurationFromProjectAsync(string sourceRoot, CancellationToken token)
    {
        var project = await ProjectService.ReadAsync(sourceRoot, token);
        var snapshot = await services.Ag32PinPlanning.ReadAsync(sourceRoot, token);
        return Ag32ConfigurationFile.Capture(project.Name, snapshot, Ag32PinPlanValues.FromSnapshot(snapshot));
    }

    private async Task ImportAg32ConfigurationAsync(string root, Ag32ConfigurationFile configuration, CancellationToken token)
    {
        EnsureNoActiveDebug();
        await ShowAg32PinMappingAsync(token);
        var snapshot = RequireAg32ConfigurationSnapshot(root);
        if (Ag32PinMapping.Planner.HasChanges)

        {
            throw new StudioXException("AG32_CONFIG_DIRTY", "当前引脚分配有未保存的图形草稿。请先保存并生成，或重新读取以放弃草稿，再导入配置。");
        }
        var preview = new Ag32ConfigurationPreviewView(currentProjectManifest!.Name, snapshot, configuration);
        preview.ApplyRequested += async plan => await RunAsync(async applyToken =>
        {
            EnsureNoActiveDebug();
            if (Ag32ImportTab.Content != preview || projectDirectory != root)
            {
                return;
            }
            await SaveAg32PinPlanAsync(root, applyToken, plan, snapshot);
            CloseAg32Tab(Ag32ImportTab);
            Status.Text = "已导入 " + configuration.ProjectName + " 的 AG32 外设配置并生成初始化代码。";
        });
        ShowAg32Import(preview);
    }

    private Ag32PinPlanSnapshot RequireAg32ConfigurationSnapshot(string root)
    {
        var snapshot = Ag32PinMapping.Planner.Snapshot;
        if (snapshot is null || root != ag32PinPlanProject || projectDirectory != root || currentProjectManifest is null)

        {
            throw new StudioXException("AG32_CONFIG_PROJECT", "请先打开当前工程的 AG32 引脚分配并读取配置。");
        }
        if (FindEditor(snapshot.SourcePath)?.IsDirty == true)

        {
            throw new StudioXException("AG32_CONFIG_DIRTY", "pins.ve 有未保存的文本修改。请先保存并重新读取引脚分配。");
        }
        return snapshot;
    }
}
