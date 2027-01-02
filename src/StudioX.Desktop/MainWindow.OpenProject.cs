namespace StudioX.Desktop;

using System.Windows;
using Microsoft.Win32;
using StudioX.Engine;

public partial class MainWindow
{
    private async void OpenProject_Click(object sender, RoutedEventArgs e) => await ChooseProjectAsync();

    public Task ChooseProjectAsync(string? directory = null, bool review = false)
    {
        if (directory is null)
        {
            var picker = new OpenFolderDialog { Title = "打开工程 · 选择 StudioX、Keil MDK 或厂商图形配置工程根目录" };
            if (picker.ShowDialog(this) != true)
            {
                return Task.CompletedTask;
            }
            directory = picker.FolderName;
        }
        // 可更新厂商导出目标或切换 CubeMX 预设，已转换的 ARM CMake 工程始终保留用户入口。
        review |= string.Equals(projectDirectory, Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), StringComparison.OrdinalIgnoreCase);
        return RunAsync(token => OpenSelectedProjectAsync(directory, token, review));
    }

    private async Task OpenSelectedProjectAsync(string directory, CancellationToken token, bool review = false)
    {
        Status.Text = "正在识别工程…";
        var progress = new Progress<string>(text => Status.Text = text);
        var plan = await new ProjectDirectoryInspector(services.CubeMx).InspectForDialogAsync(directory, review, token, progress);
        if (plan.Mdk is { } targets)
        {
            token.ThrowIfCancellationRequested();
            var target = SelectMdkTarget(targets, plan.Existing);
            if (target is null)
            {
                Status.Text = "已取消打开工程。";
                return;
            }
            Status.Text = $"正在核对 Keil MDK 目标 · {target.Name} · {target.Device}";
            var preview = await LegacyMdkService.PreviewAsync(plan.Directory, target, token);
            if (plan.Existing is { Vendor: { } previous } saved && saved.DeviceId != preview.DeviceId &&
                previous.ConfigurationFile == target.File && previous.TargetName == target.Name &&
                MessageBox.Show(this, $"原目标 {saved.DeviceId}\n当前目标 {preview.DeviceId}\n按当前目标生成根目录 CMakeLists.txt 并使旧固件失效？",
                    "核对器件变化", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                Status.Text = "已保留原工程配置。";
                return;
            }
            await ApplyVendorOpenAsync(plan, preview, token);
            return;
        }
        if (plan.Vendor is { } vendor)
        {
            // 先完成映射再请求关闭，配置不完整时保留当前工作区和全部草稿。
            var summary = $"已识别 {vendor.Generator} · {vendor.ConfigurationFile} · {vendor.DeclaredDevice}";
            ShowBottom(0);
            Log(summary);
            Log("工程目录 " + plan.Directory);
            if (vendor.DeviceSources.Count > 0)
            {
                Log("型号来源 " + string.Join("、", vendor.DeviceSources));
            }
            Log(vendor.BuildFiles.Count == 0 ? "未发现已知的构建描述，请确认已在厂商工具中生成代码。" :
                "构建描述 " + string.Join("、", vendor.BuildFiles));
            if (vendor.MissingSourceDirectories.Count > 0)

            {
                Log("工程声明的本地目录未找到 " + string.Join("、", vendor.MissingSourceDirectories) +
                                    "。请用厂商工具生成完整工程，核对固件库、启动文件和链接脚本。");
            }
            var preview = await VendorProjectService.PreviewAsync(plan.Directory, vendor, token);
            if (plan.Existing is { } previous && previous != preview &&
                MessageBox.Show(this, $"原目标 {previous.DeviceId} / {previous.EntryFile}\n当前 {preview.DeviceId} / {preview.EntryFile}\n更新工程记录并使旧固件失效？",
                    "更新厂商工程", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                Status.Text = "已保留原工程配置。";
                return;
            }
            await ApplyVendorOpenAsync(plan, preview, token);
            return;
        }
        if (plan.CubeMx is not { } inspection)
        {
            await OpenProjectAsync(plan.Directory, token, inspected: plan.Existing);
            if (plan.Warning is not null && string.Equals(projectDirectory, plan.Directory, StringComparison.OrdinalIgnoreCase))
            {
                ShowBottom(0);
                Log(plan.Warning);
                Status.Text = "工程配置未更新，详见输出。";
            }
            return;
        }
        var dialog = new CubeMxImportWindow(inspection, plan.Existing) { Owner = this };
        using var loading = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<CubeMxInspection>? pending = null;
        if (inspection.PresetsPending)

        {
            dialog.Loaded += (_, _) => pending ??= dialog.LoadPresetsAsync(inspection, plan.Existing, services.CubeMx, loading.Token);
        }
        var accepted = dialog.ShowDialog() == true;
        if (!accepted)
        {
            loading.Cancel();
        }
        try
        {
            if (pending != null)
            {
                inspection = await pending;
            }
        }
        catch (OperationCanceledException) when (!accepted && !token.IsCancellationRequested)
        {
        }
        token.ThrowIfCancellationRequested();
        if (!accepted)
        {
            Status.Text = "已取消打开工程。";
            return;
        }
        if (inspection.PresetsPending || !await CloseProjectAsync(token))
        {
            return;
        }
        await services.CubeMx.ApplyInspectionAsync(inspection, plan.Existing, dialog.ConfigurePreset, dialog.BuildType, token, progress);
        await OpenProjectAsync(plan.Directory, token);
    }

    private LegacyMdkTarget? SelectMdkTarget(IReadOnlyList<LegacyMdkTarget> targets, ProjectManifest? previous)
    {
        bool IsCurrent(LegacyMdkTarget target) =>
            previous?.Vendor is { } saved && saved.ConfigurationFile == target.File &&
            saved.TargetName == target.Name && (saved.MdkDevice ?? previous.DeviceId) == target.Device;

        // 原目标被删除、重命名或换芯片后，即使只剩一个候选也不能静默改用它。
        if (targets.Count == 1 && (previous is null || IsCurrent(targets[0])))
        {
            return targets[0];
        }
        var items = targets.OrderByDescending(IsCurrent).Select(target => new QuickPickItem(
            target.Name + (IsCurrent(target) ? "（当前）" : ""), target.Device + " · " + target.File, target)).ToArray();
        var picker = new QuickPickWindow("选择要转换为 CMake 的 Keil MDK 目标", (query, _) =>
            Task.FromResult<IReadOnlyList<QuickPickItem>>(items.Where(item =>
                item.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray()))
        {
            Owner = this
        };
        return picker.ShowDialog() == true ? picker.Selected?.Value as LegacyMdkTarget : null;
    }

    private async Task ApplyVendorOpenAsync(ProjectOpenPlan plan, ProjectManifest preview, CancellationToken token)
    {
        // 选择目标、只读预检和保存草稿都完成后才允许写入导入记录。
        if (!await CloseProjectAsync(token))
        {
            return;
        }
        using (services.Builds.AcquireMaintenance(token))

        {
            await VendorProjectService.ImportAsync(plan.Directory, preview, plan.Existing, token);
        }
        await OpenProjectAsync(plan.Directory, token);
    }
}
