namespace StudioX.Desktop;

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StudioX.Application;
using StudioX.Engine;

public partial class Ag32SoftIpView
{
    private void OpenExample_Click(object sender, RoutedEventArgs e) =>
        Change(Ag32PinPlanningService.CounterExample(), 2);

    private async void ImportPackage_Click(object sender, RoutedEventArgs e)
    {
        var check = sender == CheckSource;
        var picker = new OpenFileDialog
        {
            Title = check ? "选择可信的开放包并运行参数自检" : "选择可信的软 IP 源码包",
            Filter = "StudioX 软 IP 清单|ip.json",
            FileName = "ip.json",
            CheckFileExists = true
        };
        if (picker.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }
        if (check)
        {
            await CheckSourceAsync(picker.FileName);
            return;
        }
        await ReviewAsync(() => Ag32PinPlanningService.ImportSoftIpAsync(picker.FileName), false);
    }

    internal void AddPackage(Ag32IpPackage package)
    {
        if (package.Layout?.Binding == null)
        {
            if (blocks.Any(p => p.Package?.Descriptor.Id == package.Descriptor.Id && p.Package != package))
            {
                Report($"{package.Descriptor.Id} 已有不同的工程副本，请通过“导入 IP”检查版本兼容性。", true);
                return;
            }
            AddPeripheral(Ag32SoftIpKind.Open, package);
            return;
        }
        var kind = Enum.Parse<Ag32SoftIpKind>(package.Layout.Binding);
        if (!ReferenceEquals(package, Ag32BuiltInIp.For(kind)))
        {
            throw new InvalidOperationException("专用包必须使用随程序发布的原始模板。");
        }
        if (kind == Ag32SoftIpKind.Registers && (HasBank || HasManualBus) ||
            kind == Ag32SoftIpKind.Encoder && blocks.Any(p => p.Kind == kind))
        {
            Report("已有 AHB 从端或编码器组。请在现有模块上修改配置。", true);
            return;
        }
        AddDedicated(kind);
    }

    private void CustomMap_Click(object sender, RoutedEventArgs e)
    {
        if (updating || blocks.ElementAtOrDefault(active) is not { Kind: Ag32SoftIpKind.Registers } bank)
        {
            return;
        }
        Replace(active, bank with
        {
            Map = CustomMap.IsChecked == true ? new Ag32AhbMap() : null
        });
    }

    private void EditMap(Func<Ag32AhbMap, Ag32AhbMap> edit, bool keepField = true)
    {
        // 文本框连续编辑时，始终合并到最新快照，不能以创建控件时的旧值覆盖其它行。
        if (updating || blocks.ElementAtOrDefault(active) is not { Map: { } map } bank)
        {
            return;
        }
        Replace(active, bank with
        {
            Map = edit(map)
        }, keepField);
    }

    private static uint? ParseUnsigned(string value)
    {
        var text = value.AsSpan().Trim();
        var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        return uint.TryParse(hex ? text[2..] : text, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
            CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 5, 0, 3)
    };

    private string WordUsage(Ag32SoftIp bank, int index)
    {
        var owner = blocks.FirstOrDefault(b => b.WordIndices.Contains(index));
        if (owner != null)
        {
            return owner.RegisterName(index);
        }
        var sinks = blocks.Where(p => p.InputSources.Any(s =>
            s.StartsWith($"{bank.Name}.{index}.", StringComparison.Ordinal))).Select(p => p.Name);
        return string.Join("、", sinks);
    }

    private string[] WordChoices()
    {
        var bank = blocks.FirstOrDefault(b => b.Kind == Ag32SoftIpKind.Registers);
        var map = bank?.Map ?? new Ag32AhbMap();
        return [.. Enumerable.Range(0, Ag32AhbMap.MaxWords).Select(i =>
        {
            if (bank == null || i >= bank.Parameter)
{
return $"字 {i} · 自动扩容";
}
            var usage = WordUsage(bank, i);
            return $"字 {i} · +0x{map[i].Offset:X3} · {map[i].Access}" + (usage.Length == 0 ? "" : " · " + usage);
        })];
    }

    // 手动选中高字号时一次完成扩容和接线，撤销也只需一步。已有字的权限由用户决定。
    private void AssignWord(Ag32SoftIp ip, int index, Ag32AhbAccess access)
    {
        var row = Array.FindIndex(blocks, b => b.Kind == Ag32SoftIpKind.Registers);
        if (row < 0 || index < blocks[row].Parameter)
        {
            Replace(active, ip);
            return;
        }
        var next = blocks.ToArray();
        var bank = Ag32AhbMap.Resize(next[row], index + 1, next);
        var map = bank.Map ?? new Ag32AhbMap();
        if (map[index].Access != access)
        {
            bank = bank with
            {
                Map = map.WithWord(index, map[index] with
                {
                    Access = access
                })
            };
        }
        next[row] = bank;
        next[active] = ip;
        Change(next, active);
    }

    private void ShowMap(Ag32SoftIp block, bool keepField)
    {
        CustomMap.Visibility = block.Kind == Ag32SoftIpKind.Registers ? Visibility.Visible : Visibility.Collapsed;
        CustomMap.IsEnabled = !blocks.Any(p => p.Package?.Layout?.HasRegisterWindow == true);
        CustomMap.IsChecked = block.Map != null;
        if (keepField)
        {
            return;
        }
        MapRows.Children.Clear();
        if (block.Kind != Ag32SoftIpKind.Registers)
        {
            return;
        }
        if (block.Parameter >= 8 || block.LogicOnly)
        {
            var logic = new CheckBox
            {
                Name = "LogicOnly",
                Content = "寄存器组不使用 BRAM",
                IsChecked = block.LogicOnly,
                Margin = new Thickness(0, 6, 0, 0),
                ToolTip = "通用读写字达到 8 个时，默认用 BUSCLK 驱动 1 块 M9K，访问这些字会增加等待。勾选后保留全部 BRAM 和原等待拍数，切片占用会增加。"
            };
            logic.Click += (_, _) =>
            {
                if (!updating)
                {
                    Replace(active, blocks[active] with
                    {
                        LogicOnly = logic.IsChecked == true
                    });
                }
            };
            MapRows.Children.Add(logic);
        }
        if (block.Map is not { } map)
        {
            foreach (var word in WordChoices().Take(block.Parameter))
            {
                MapRows.Children.Add(Caption(word));
            }
            MapRows.Children.Add(Caption("状态 · +0x010 · 读状态 / 写命令"));
            return;
        }
        MapRows.Children.Add(Caption($"基址 0x{Ag32AhbMap.BaseAddress:X8} · 偏移 0x000–0xFFC，4 字节对齐"));
        for (var i = 0; i <= block.Parameter; i++)
        {
            var index = i;
            var status = i == block.Parameter;
            var usage = status ? "" : WordUsage(block, i);
            if (usage.Length != 0)
            {
                MapRows.Children.Add(Caption(usage));
            }
            var fixedWord = !status && blocks.Any(p => p.Package?.Layout?.HasRegisterWindow == true && p.WordIndices.Contains(i));
            var current = status ? map.StatusOffset : map[i].Offset;
            var row = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            row.ColumnDefinitions.Add(new()
            {
                Width = GridLength.Auto
            });
            row.ColumnDefinitions.Add(new()
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            row.ColumnDefinitions.Add(new()
            {
                Width = new GridLength(1.3, GridUnitType.Star)
            });
            var label = Caption(status ? "状态" : $"字 {i}");
            label.MinWidth = 48;
            row.Children.Add(label);
            var field = new TextBox
            {
                IsReadOnly = fixedWord,
                Name = status ? "StatusOffset" : "Offset" + i,
                Text = current < 0 ? "" : $"0x{current:X3}",
                MaxLength = 10,
                Margin = new Thickness(0, 0, 6, 0),
                ToolTip = "字节偏移，可输入十进制或 0x 十六进制"
            };
            field.TextChanged += (_, _) =>
            {
                var offset = ParseUnsigned(field.Text) is uint n && n <= int.MaxValue ? (int)n : -1;
                EditMap(m => status ? m with { StatusOffset = offset } : m.WithWord(index, m[index] with { Offset = offset }));
            };
            Grid.SetColumn(field, 1);
            row.Children.Add(field);
            if (status)
            {
                var fixedAccess = Caption("读状态 / 写命令");
                Grid.SetColumn(fixedAccess, 2);
                row.Children.Add(fixedAccess);
            }
            else
            {
                var access = new ComboBox
                {
                    IsEnabled = !fixedWord,
                    Name = "Access" + i,
                    ItemsSource = new[] { "RW 读写", "RO 只读", "WO 只写" },
                    SelectedIndex = (int)map[i].Access
                };
                access.SelectionChanged += (_, _) =>
                {
                    if (access.SelectedIndex >= 0)

                    {
                        EditMap(m => m.WithWord(index, m[index] with { Access = (Ag32AhbAccess)access.SelectedIndex }));
                    }
                };
                Grid.SetColumn(access, 2);
                row.Children.Add(access);
            }
            MapRows.Children.Add(row);
        }

        MapRows.Children.Add(Caption("中断输出"));
        var line = new ComboBox { Name = "InterruptLine", SelectedIndex = -1 };
        line.ItemsSource = new[] { "关闭", "LOCAL_INT0", "LOCAL_INT1", "LOCAL_INT2", "LOCAL_INT3" };
        line.SelectedIndex = map.Interrupt + 1;
        line.SelectionChanged += (_, _) =>
        {
            if (line.SelectedIndex < 0)
            {
                return;
            }
            var irq = line.SelectedIndex - 1;
            EditMap(m => m with { Interrupt = irq, InterruptMask = irq < 0 ? 0 : m.InterruptMask }, false);
        };
        MapRows.Children.Add(line);
        if (map.Interrupt < 0)
        {
            return;
        }
        var mask = new TextBox { Name = "InterruptMask", Text = $"0x{map.InterruptMask:X8}", MaxLength = 10 };
        MapRows.Children.Add(Caption("中断掩码 · 按状态位选取"));
        MapRows.Children.Add(mask);
        var choices = new List<(CheckBox Box, uint Flag)>();
        for (var bit = 0; bit < 32; bit++)
        {
            var owner = blocks.FirstOrDefault(p => p.StatusBits().Any(s => s.Bit == bit) || p.ReservesStatus(bit));
            if (owner == null)
            {
                continue;
            }
            var flag = 1u << bit;
            var kind = owner.Kind switch
            {
                Ag32SoftIpKind.Edge => "事件",
                Ag32SoftIpKind.Encoder when bit < 16 => "位置",
                Ag32SoftIpKind.Pwm => "故障",
                _ => "电平"
            };
            var source = owner.Settings == null ? owner.Name : owner.StatusBits().First(s => s.Bit == bit).Signal;
            var box = new CheckBox
            {
                Name = "Source" + bit,
                Content = Caption($"[{bit}] {source} · {kind}"),
                IsChecked = (map.InterruptMask & flag) != 0
            };
            box.Click += (_, _) =>
            {
                var previous = ParseUnsigned(mask.Text) ?? 0;
                mask.Text = $"0x{(box.IsChecked == true ? previous | flag : previous & ~flag):X8}";
            };
            choices.Add((box, flag));
            MapRows.Children.Add(box);
        }
        mask.TextChanged += (_, _) =>
        {
            var value = ParseUnsigned(mask.Text) ?? 0;
            foreach (var (box, flag) in choices)
            {
                box.IsChecked = (value & flag) != 0;
            }
            EditMap(m => m with { InterruptMask = value });
        };
    }
}
