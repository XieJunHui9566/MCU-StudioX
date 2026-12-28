namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Application;
using StudioX.Engine;
using static Ag32SoftIpViewLabels;

public partial class Ag32SoftIpView
{
    private readonly StackPanel multiRoutes = new();

    private void SharedExample_Click(object sender, RoutedEventArgs e)
    {
        Change(Ag32PinPlanningService.SharedBankExample(), 4);
        Graph.ScrollToTop();
    }

    private void PeakExample_Click(object sender, RoutedEventArgs e)
    {
        Change(Ag32PinPlanningService.PeakExample(), 0);
        Graph.ScrollToTop();
    }

    private void EditMulti(Func<Ag32IpSettings, Ag32IpSettings> change, bool keepField = false)
    {
        if (updating || blocks.ElementAtOrDefault(active) is not { Settings: { } config } ip)
        {
            return;
        }
        Replace(active, ip with
        {
            Settings = change(config)
        }, keepField);
    }

    private void ShowMulti(Ag32SoftIp ip, bool keepField)
    {
        var config = ip.Settings!;
        var layout = ip.Package!.Layout!;
        if (!keepField)
        {
            MultiFields.Children.Clear();
            for (var i = 0; i < layout.Parameters.Length; i++)
            {
                var index = i;
                var p = layout.Parameters[i];
                var field = new TextBox { Name = "Value_" + p.Name, Text = config.Values[i].ToString(), MaxLength = 8 };
                field.TextChanged += (_, _) => EditMulti(c => c with
                {
                    Values = c.Values.SetItem(index, int.TryParse(field.Text, out var n) ? n : -1)
                }, true);
                MultiFields.Children.Add(Caption($"{p.Label} · {p.Name} · {p.Minimum}–{p.Maximum}"));
                MultiFields.Children.Add(field);
            }
            if (layout.HasRegisterWindow)
            {
                ShowWindow(config, layout);
            }
            MultiFields.Children.Add(multiRoutes);
        }
        // 改参数时只重建受位宽影响的接线和字选择，保留文本框的焦点与光标。
        multiRoutes.Children.Clear();
        for (var i = 0; i < layout.Inputs.Length; i++)
        {
            var index = i;
            var port = layout.Inputs[i];
            var width = layout.Width(port.Width, config);
            var choices = new List<string> { "zero" };
            if (width <= 8)
            {
                choices.Add("MCU");
            }
            choices.AddRange(blocks.Where((_, j) => active != j).SelectMany(b => Compatible(b, width)));
            SelectPort(true, port.Name, width, choices, config.Sources[i],
                value => EditMulti(c => c with { Sources = c.Sources.SetItem(index, value) }));
        }
        for (var i = 0; i < layout.Outputs.Length; i++)
        {
            var index = i;
            var port = layout.Outputs[i];
            var width = layout.Width(port.Width, config);
            var choices = new List<string> { "local" };
            if (width <= 8)
            {
                choices.Add("gpio");
            }
            if (layout.FormatVersion == 3 && width <= 8)
            {
                choices.Add("pads");
            }
            if (HasBank && width is >= 1 and <= 32)
            {
                var occupied = blocks.Where((_, j) => j != active).SelectMany(b => b.StatusBits()).Select(s => s.Bit).ToHashSet();
                foreach (var (bit, signal) in ip.StatusBits())

                {
                    if (signal.Split('[')[0] != ip.Name + "." + port.Name)
                    {
                        occupied.Add(bit);
                    }
                }
                for (var first = 0; first + width <= 32; first++)

                {
                    if (!Enumerable.Range(first, width).Any(bit => occupied.Contains(bit) || blocks.Any(p => p.ReservesStatus(bit))))

                    {
                        choices.Add("status." + first);
                    }
                }
            }
            if (port.Interrupt)
            {
                multiRoutes.Children.Add(Caption("中断电平 · " + port.Name + " · 请在寄存器组选中对应状态位"));
            }
            SelectPort(false, port.Name, width, choices, config.Targets[i],
                value => EditMulti(c => c with { Targets = c.Targets.SetItem(index, value) }));
        }
        var words = WordChoices();
        for (var i = 0; i < layout.Registers.Length; i++)
        {
            var index = i;
            var r = layout.Registers[i];
            if (layout.FormatVersion == 3)
            {
                multiRoutes.Children.Add(Caption($"+0x{r.Offset:X2} · {r.Name} · {r.Access} · {layout.Width(r.Width, config)} 位"));
                continue;
            }
            multiRoutes.Children.Add(Caption($"{r.Name} · {layout.Width(r.Width, config)} 位 · {r.Access}"));
            var picker = new ComboBox { Name = "Word_" + r.Name };
            picker.ItemsSource = words;
            picker.SelectedIndex = config.Words[i];
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedIndex >= 0)

                {
                    AssignWord(ip with
                    {
                        Settings = config with
                        {
                            Words = config.Words.SetItem(index, picker.SelectedIndex)
                        }
                    },
                                            picker.SelectedIndex, r.Access);
                }
            };
            multiRoutes.Children.Add(picker);
        }
        var note = layout.Registers.IsEmpty ? "纯逻辑 · 不占 AHB 寄存器。外部异步输入请先接同步器。" :
            layout.HasRegisterWindow ? "偏移、权限和位域来自 ip.json。自检只仿真当前核。" :
            "寄存器和状态位从所选起始位向高位连续接线。请在寄存器组中修改地址与权限。";
        Help.Text = $"{layout.Id}  v{layout.Version} · {note}" +
            (config.Targets.Contains("pads") ? " 封装脚须由 SYSCLK 寄存器直接驱动。应用后按位绑定，pad0 对应最低位。" : "");

        void SelectPort(bool input, string name, int width, List<string> choices, string selected, Action<string> update)
        {
            var picker = new ComboBox { Name = (input ? "Input_" : "Output_") + name };
            multiRoutes.Children.Add(Caption($"{(input ? "输入" : "输出")} {name} · {width} 位"));
            Fill(picker, choices, selected, width: width);
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is Endpoint endpoint)
                {
                    update(endpoint.Key);
                }
            };
            multiRoutes.Children.Add(picker);
        }
    }

    private void PickPort(bool input, string name)
    {
        var id = (input ? "Input_" : "Output_") + name;
        var picker = multiRoutes.Children.OfType<ComboBox>().FirstOrDefault(p => p.Name == id);
        if (picker == null)
        {
            return;
        }
        picker.BringIntoView();
        picker.Focus();
        picker.IsDropDownOpen = true;
    }
}
