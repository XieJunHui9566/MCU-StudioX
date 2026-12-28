namespace StudioX.Desktop;

using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

public partial class Ag32SoftIpView
{
    internal Func<Ag32SoftIp, Ag32SoftIp[], Task<HdlWaveform>>? SelfTest
    {
        get; init;
    }
    internal Func<Ag32IpPackage, Ag32SoftIp[]?, IProgress<string>, CancellationToken, Task<int>>? CheckPackage
    {
        get; init;
    }
    private CancellationTokenSource? packageCheck;

    private void CancelCheck_Click(object sender, RoutedEventArgs e) => packageCheck?.Cancel();

    internal Task<bool> CheckSourceAsync(string file) => CheckAsync(file, null);

    private async Task<bool> CheckAsync(string? file, Ag32IpPackage? candidate, Ag32SoftIp[]? design = null)
    {
        if (CheckPackage == null || saving)
        {
            Report("请在工程工作台中检查 IP 包。");
            return false;
        }
        using var source = new CancellationTokenSource();
        packageCheck = source;
        saving = true;
        var paletteEnabled = Palette.IsEnabled;
        Tools.IsEnabled = Palette.IsEnabled = Examples.IsEnabled = Editor.IsEnabled = false;
        Actions.Visibility = Visibility.Collapsed;
        CancelCheck.Visibility = Visibility.Visible;
        try
        {
            Report("正在检查 IP 包…");
            var package = candidate ?? await Ag32PinPlanningService.ImportSoftIpAsync(file!, source.Token);
            var progress = new Progress<string>(message =>
            {
                if (packageCheck == source)
                {
                    Report("正在仿真 " + message);
                }
            });
            var count = await CheckPackage(package, design, progress, source.Token);
            source.Token.ThrowIfCancellationRequested();
            Report($"{package.Descriptor.Id} · {count} 组 RTL 自检通过。未挂载，未验证工程时序和实板。");
            return true;
        }
        catch (OperationCanceledException)
        {
            Report("IP 包检查已取消。");
        }
        catch (Exception ex) when (ex is StudioXException or IOException or UnauthorizedAccessException)
        {
            Report(ex.Message, true);
        }
        finally
        {
            packageCheck = null;
            saving = false;
            CancelCheck.Visibility = Visibility.Collapsed;
            Actions.Visibility = Visibility.Visible;
            Tools.IsEnabled = Examples.IsEnabled = Editor.IsEnabled = true;
            Palette.IsEnabled = paletteEnabled;
        }
        return false;
    }

    private void Library_Click(object sender, RoutedEventArgs e)
    {
        var choices = new WrapPanel();
        try
        {
            var titles = Ag32BuiltInIp.Catalog().ToDictionary(p => p.Descriptor.Id, p => p.Descriptor.Title);
            foreach (var file in Ag32PinPlanningService.ListSoftIpLibrary())
            {
                var id = Path.GetFileName(Path.GetDirectoryName(file))!;
                var label = titles.TryGetValue(id, out var title) ? $"{title} · {id}" : id;
                AddChoice(choices, label, async () =>
                {
                    saving = true;
                    IsEnabled = false;
                    try
                    {
                        var package = await Ag32PinPlanningService.ImportSoftIpAsync(file);
                        AddPackage(package);
                    }
                    catch (Exception ex) when (ex is StudioXException or IOException or UnauthorizedAccessException)
                    {
                        Report(ex.Message, true);
                    }
                    finally
                    {
                        IsEnabled = true;
                        saving = false;
                    }
                }, file);
            }
            if (choices.Children.Count == 0)
            {
                Report("没有随附的软 IP，可以通过“导入 IP…”选择本地 ip.json。");
            }
            else
            {
                ShowChoices("IP 库 · 选择模块加入草稿", choices);
            }
        }
        catch (Exception ex) when (ex is StudioXException or IOException or UnauthorizedAccessException)
        {
            Report(ex.Message, true);
        }
    }

    private void ShowBudget(Ag32IpEstimate estimate)
    {
        if (blocks.Length == 0)
        {
            return;
        }
        BudgetPanel.Visibility = Visibility.Visible;
        var state = estimate.Over ? "超预算" : estimate.Unknown != 0 ? $"另有 {estimate.Unknown} 个核未估算" :
            estimate.Close ? "接近预算" : "预算内";
        BudgetText.Text = $"预估 · LUT {estimate.Lut}/{Ag32IpEstimate.LutBudget}   M9K {estimate.M9k}/{Ag32IpEstimate.M9kBudget} · {state}";
        var color = estimate.Over ? "DiagnosticError" : estimate.Close ? "DiagnosticWarning" : "DiagnosticSuccess";
        LutMeter.Maximum = Ag32IpEstimate.LutBudget;
        RamMeter.Maximum = Ag32IpEstimate.M9kBudget;
        LutMeter.Value = estimate.Lut;
        RamMeter.Value = estimate.M9k;
        LutMeter.SetResourceReference(ForegroundProperty, color);
        RamMeter.SetResourceReference(ForegroundProperty, color);
        BudgetText.SetResourceReference(ForegroundProperty, color);
    }

    private void ShowWindow(Ag32IpSettings config, Ag32IpLayout layout)
    {
        MultiFields.Children.Add(Caption($"AHB 窗口 · {layout.WindowBytes} 字节 · {(config.Locked ? "手动锁定" : "自动分配")}"));
        var row = new WrapPanel();
        var address = new TextBox
        {
            Name = "WindowOffset",
            MinWidth = 82,
            Text = $"0x{config.WindowOffset:X3}",
            MaxLength = 5,
            ToolTip = $"相对 0x{Ag32AhbMap.BaseAddress:X8} 的十六进制偏移，按窗口大小对齐",
            Margin = new Thickness(0, 0, 6, 6)
        };
        row.Children.Add(address);
        void Move(int? offset)
        {
            try
            {
                Change(Ag32IpLayout.MoveWindow(blocks, active, offset), active);
            }
            catch (StudioXException ex)
            {
                Report(ex.Message, true);
            }
        }
        var manual = new Button { Content = "锁定", Margin = new Thickness(0, 0, 6, 6) };
        manual.Click += (_, _) =>
        {
            var value = address.Text.Trim();
            if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                value = value[2..];
            }
            if (int.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var offset))
            {
                Move(offset);
            }
            else
            {
                Report("请输入窗口起始偏移，例如 0x200。", true);
            }
        };
        row.Children.Add(manual);
        var auto = new Button { Content = "自动分配", Margin = new Thickness(0, 0, 0, 6) };
        auto.Click += (_, _) => Move(null);
        row.Children.Add(auto);
        MultiFields.Children.Add(row);
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (SelfTest == null || saving)
        {
            Report("请在工程工作台中运行自检。");
            return;
        }
        if (blocks.ElementAtOrDefault(active) is not { } ip)
        {
            return;
        }
        saving = true;
        IsEnabled = false;
        try
        {
            Report("正在隔离目录仿真当前核…");
            var wave = await SelfTest(ip, blocks.ToArray());
            // 切到其他文档时 WPF 会卸载视图；自检结果仍属于本标签。
            var viewer = new HdlWaveformView();
            viewer.SetWaveform(wave);
            Report($"{ip.Name} 自检通过 · {wave.Signals.Length} 条信号 · 未验证片内互联和实板。");
            IsEnabled = true;
            ShowDetail($"RTL 自检 · {ip.Name} · {wave.Signals.Length} 条信号", viewer);
        }
        catch (OperationCanceledException)
        {
            Report("自检已取消。");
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
    }
}
