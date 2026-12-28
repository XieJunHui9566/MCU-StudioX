namespace StudioX.Desktop;

using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;

public partial class Ag32SoftIpView
{
    internal Ag32IpLibraryService? IpLibrary
    {
        get; init;
    }

    private void Package_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }
        e.Handled = true;
        e.Effects = !saving && (e.AllowedEffects & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void Package_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (saving)
        {
            return;
        }
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } paths)
        {
            Report("请一次拖入一个 IP 包目录或 ip.json 文件。", true);
            return;
        }
        e.Effects = DragDropEffects.Copy;
        await ReviewAsync(() => Ag32PinPlanningService.ImportSoftIpAsync(paths[0]), false);
    }

    private void CreateIp_Click(object sender, RoutedEventArgs e)
    {
        if (saving)
        {
            return;
        }
        var wizard = new Ag32IpWizardView(blocks.Length < Ag32SoftIp.MaxInstances);
        wizard.Created += () =>
        {
            ShowDesign();
            Report($"已创建 {wizard.ManifestPath}。尚未运行自检。");
            if (wizard.Mount.IsChecked == true)
            {
                AddPackage(wizard.Package!);
            }
        };
        ShowDetail("制作开放 IP · 格式 3", wizard);
    }

    private void Versions_Click(object sender, RoutedEventArgs e)
    {
        if (saving)
        {
            return;
        }
        if (IpLibrary == null)
        {
            Report("请在工程工作台中管理个人 IP 库。");
            return;
        }
        var operations = new WrapPanel();
        AddChoice(operations, "检查并收录本地包…", async () =>
        {
            var picker = new OpenFileDialog { Title = "选择可信的格式 3 开放包", Filter = "软 IP 清单|ip.json" };
            if (picker.ShowDialog(Window.GetWindow(this)) == true)

            {
                await ReviewAsync(() => Ag32PinPlanningService.ImportSoftIpAsync(picker.FileName), true);
            }
        });
        if (blocks.ElementAtOrDefault(active)?.Package is { Layout.FormatVersion: 3 } current)
        {
            var label = $"{current.Descriptor.Id} {current.Descriptor.Version}";
            AddChoice(operations, "检查并收录当前版本 · " + label, () => ReviewAsync(() => Task.FromResult(current), true));
            AddChoice(operations, "导出工程副本 · " + label, async () =>
            {
                var picker = new OpenFolderDialog { Title = $"选择父目录，将新建 {current.Descriptor.Id} 子目录" };
                if (picker.ShowDialog(Window.GetWindow(this)) != true)
                {
                    return;
                }
                saving = true;
                IsEnabled = false;
                try
                {
                    Report("已导出 " + await Ag32IpLibraryService.ExportAsync(current, picker.FolderName));
                }
                catch (Exception ex) when (ex is StudioXException or IOException or UnauthorizedAccessException)
                {
                    Report(ex.Message, true);
                }
                finally
                {
                    saving = false;
                    IsEnabled = true;
                }
            });
        }
        var choices = new WrapPanel();
        try
        {
            var entries = IpLibrary.List();
            if (entries.Length == 0)
            {
                choices.Children.Add(Caption("个人库为空。检查并收录可信的格式 3 开放包后，可在此切换版本。"));
            }
            foreach (var (id, version) in entries)
            {
                var prior = blocks.FirstOrDefault(p => p.Package?.Descriptor.Id == id)?.Package;
                var op = prior == null ? "添加" : version == prior.Descriptor.Version ? "当前版本 · 添加实例" :
                    Version.Parse(version) > Version.Parse(prior.Descriptor.Version) ? "升级" : "回退";
                AddChoice(choices, $"{id}  {version} · {op}", () => ReviewAsync(() => IpLibrary.ReadAsync(id, version), false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StudioXException)
        {
            choices.Children.Add(Caption(ex.Message));
        }
        var versions = new StackPanel();
        versions.Children.Add(operations);
        versions.Children.Add(Caption("个人库 · 已收录的版本"));
        versions.Children.Add(choices);
        ShowChoices("版本管理", versions);
    }

    private async Task ReviewAsync(Func<Task<Ag32IpPackage>> load, bool archiveOnly)
    {
        if (saving)
        {
            return;
        }
        try
        {
            // 从检查到切换始终使用同一份快照，不再次读取用户可编辑的目录。
            Ag32IpPackage package;
            saving = true;
            IsEnabled = false;
            try
            {
                package = await load();
            }
            finally
            {
                IsEnabled = true;
                saving = false;
            }
            if (package.Layout is not { FormatVersion: 3, Binding: null })
            {
                if (archiveOnly)
                {
                    Report("个人库只支持格式 3 开放包。", true);
                }
                else
                {
                    AddPackage(package);
                }
                return;
            }
            var id = package.Descriptor.Id;
            var prior = blocks.FirstOrDefault(p => p.Package?.Descriptor.Id == id)?.Package;
            Ag32SoftIp[]? next = null;
            var message = "已通过静态校验。添加到草稿不会运行包内代码。仅导入可信来源，应用前请检查接线并运行自检。";
            var action = "加入草稿";
            if (archiveOnly)
            {
                message = "将在隔离目录运行参数自检。通过后写入个人库，工程保持原样。仅收录可信源码。";
                action = "检查并收录";
            }
            else if (prior != null && prior != package)
            {
                (next, message) = Ag32IpLibraryService.PreviewChange(snapshot, links, blocks, package);
                message += "\n\n仅使用可信源码。自检通过后在个人库保留前后两个版本，再更新草稿。应用前可撤销。";
                action = "检查并切换";
            }
            else if (blocks.Length >= Ag32SoftIp.MaxInstances)
            {
                Report("请先为新实例留出位置。", true);
                return;
            }
            var review = new Ag32IpReviewView(package, message, action);
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            review.Accept.Click += (_, _) =>
            {
                ShowDesign();
                decision.TrySetResult(true);
            };
            ShowDetail($"检查开放 IP 接口 · {id} {package.Descriptor.Version}", review, () => decision.TrySetResult(false));
            if (!await decision.Task)
            {
                return;
            }
            if (!archiveOnly && next == null)
            {
                AddPackage(package);
                return;
            }
            if (IpLibrary == null)
            {
                Report("请在工程工作台中管理版本。", true);
                return;
            }
            if (!await CheckAsync(null, package, next ?? blocks))
            {
                return;
            }
            saving = true;
            IsEnabled = false;
            try
            {
                if (next != null)
                {
                    await IpLibrary.StoreAsync(prior!);
                }
                await IpLibrary.StoreAsync(package);
                if (next != null)
                {
                    Change(next, active);
                }
                Report($"{id} {package.Descriptor.Version} 自检通过。" +
                    (next == null ? "已收录到个人库，工程未修改。" : "已切换全部同名实例，应用后请重新联合编译。"));
            }
            finally
            {
                saving = false;
                IsEnabled = true;
            }
        }
        catch (Exception ex) when (ex is StudioXException or IOException or UnauthorizedAccessException)
        {
            Report(ex.Message, true);
        }
    }
}
