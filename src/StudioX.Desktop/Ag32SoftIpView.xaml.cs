namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Application;
using StudioX.Engine;
using static Ag32SoftIpViewLabels;

public partial class Ag32SoftIpView : UserControl
{
    private readonly Ag32PinPlanSnapshot snapshot;
    private Ag32InterconnectLink[] links;
    private readonly Func<Ag32SoftIp[], Task> save;
    private sealed record Draft(Ag32SoftIp[] Blocks, int Active);
    private readonly Stack<Draft> undo = new();
    private readonly Stack<Draft> redo = new();
    private Ag32SoftIp[] blocks;
    private int active;
    private bool updating;
    private bool saving
    {
        get;
        set
        {
            field = value;
            StateChanged?.Invoke();
        }
    }
    private Point? origin;
    private Ag32SoftIp[] Original => snapshot.Interconnect!.Ips;
    private bool HasBank => blocks.Any(p => p.Kind == Ag32SoftIpKind.Registers);
    private bool HasManualBus => Original.All(p => p.Kind != Ag32SoftIpKind.Registers) &&
        snapshot.Interconnect!.SystemPorts.Any(p => p.StartsWith("mem_ahb_", StringComparison.Ordinal));

    internal Ag32SoftIpView(Ag32PinPlanSnapshot model, Ag32InterconnectLink[] draft,
        Func<Ag32SoftIp[], Task> apply, bool example = false)
    {
        snapshot = model;
        links = draft;
        save = apply;
        blocks = Original.Select(p => p.Kind == Ag32SoftIpKind.OneWire ? p with { Parameter = OneWireMhz } : p).ToArray();
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                QueuePaths();
            }
        };
        foreach (var button in Palette.Children.OfType<Button>())

        {
            if (Enum.TryParse<Ag32SoftIpKind>(button.Tag as string, out var kind))

            {
                button.Content = Ag32BuiltInIp.For(kind).Descriptor.Title;
            }
        }
        if (example)
        {
            LoadExample();
        }
        else
        {
            Refresh(Array.FindIndex(blocks, p => p.Kind is Ag32SoftIpKind.Pwm or Ag32SoftIpKind.Spi or Ag32SoftIpKind.OneWire));
        }
    }

    private void Workspace_Changed(object sender, SizeChangedEventArgs e)
    {
        DockPanel.SetDock(Actions, e.NewSize.Width < FontSize * 38 ? Dock.Top : Dock.Right);
    }

    private void LoadExample() => Change([
        new("key", Ag32SoftIpKind.Sync, "MCU", 2, "local"),
        new("filter", Ag32SoftIpKind.Debounce, "key.out", DefaultSamples(), "status.0"),
        new("event1", Ag32SoftIpKind.Edge, "filter.out", 1, "status.1"),
        new("regs", Ag32SoftIpKind.Registers, "AHB", 2, "local")
    ], 1);

    private int DefaultSamples()
    {
        const decimal windowMicroseconds = 5000;
        return snapshot.Clocks.SysMhz is decimal mhz && mhz > 0 && mhz <= 16777216m / windowMicroseconds
            ? (int)Math.Ceiling(mhz * windowMicroseconds) : 1000000;
    }
    private void Example_Click(object sender, RoutedEventArgs e)
    {
        if (!Busy && blocks.Length == 0 && !HasManualBus)
        {
            LoadExample();
        }
    }
    private async void Interlock_Click(object sender, RoutedEventArgs e)
    {
        var design = Ag32PinPlanningService.InterlockExample();
        Change(design, Array.FindIndex(design, ip => ip.Name == "guard"));
        ShowActiveModule();
        var example = PreviewReady;
        await example;
        if (example == PreviewReady && Apply.IsEnabled && !Busy && !snapshot.Interconnect!.NeedsIpRefresh)

        {
            Report("字 0 · 位 2–0 选通道，位 3 使能，位 4/5 请求 A/B。停机输入及请求全低后，位 6 从 0 写 1 解锁。字 1 发送 SPI。状态位 0 故障，位 1 帧被阻止。外部输入经两级同步。");
        }
    }

    private async void Handshake_Click(object sender, RoutedEventArgs e)
    {
        Change(Ag32PinPlanningService.HandshakeExample(), 1);
        var example = PreviewReady;
        await example;
        if (example == PreviewReady && Apply.IsEnabled && !Busy && !snapshot.Interconnect!.NeedsIpRefresh)

        {
            Report("复位后请求保持低，等 armed 再发。ready 置高允许接收。请求保持到 ack 置高，撤销请求并等待 ack 回低。跨域返回的 ack 和 armed 也需同步。状态位 0 写 1 清除。");
        }
    }

    private void MotionExample_Click(object sender, RoutedEventArgs e) => Change([
        new("axis", Ag32SoftIpKind.Encoder, "PAD", 8, "position") { Channels = 4, Divider = 16 },
        new("drive", Ag32SoftIpKind.Pwm, "axis.error0", 5000, "pads") { Center = true, DeadTicks = 20 },
        new("regs", Ag32SoftIpKind.Registers, "AHB", 1, "local")
    ], 1);

    private void AddPeripheral(Ag32SoftIpKind kind, Ag32IpPackage? package = null)
    {
        if (blocks.Length >= Ag32SoftIp.MaxInstances)
        {
            return;
        }
        var next = blocks.ToList();
        string Unique(string prefix) => Enumerable.Range(1, Ag32SoftIp.MaxInstances)
            .Select(i => prefix + i).First(n => next.All(p => !p.Name.Equals(n, StringComparison.OrdinalIgnoreCase)));
        if (package?.Layout is { } spec)
        {
            var row = next.FindIndex(p => p.Kind == Ag32SoftIpKind.Registers);
            var config = spec.Defaults();
            if (spec.Registers.Length != 0)
            {
                if (row < 0)
                {
                    if (next.Count == Ag32SoftIp.MaxInstances - 1 || HasManualBus)
                    {
                        Report("请先为此模块留出 AHB 总线和寄存器组的位置。", true);
                        return;
                    }
                    row = next.Count;
                    next.Add(new(Unique("regs"), Ag32SoftIpKind.Registers, "AHB", 1, "local"));
                }
                if (!spec.TryBind(next[row], next, out config, out var updated))
                {
                    Report($"共享上限 {Ag32AhbMap.MaxWords} 字。需要 {spec.Registers.Length} 个独占字（{string.Join("、", spec.Registers.Select(r => r.Access))}），请检查权限、位连线、窗口空间及可用状态位。", true);
                    return;
                }
                next[row] = updated;
            }
            var prefix = char.IsAsciiDigit(spec.Id[^1]) ? spec.Id + "_" : spec.Id;
            next.Add(new(Unique(prefix), kind, "ports", 0, "local")
            {
                Package = package,
                Settings = config
            });
            Change(next.ToArray(), next.Count - 1);
            ShowActiveModule();
            return;
        }
        if (package is { Access: null })
        {
            var source = DefaultSignal(blocks.ElementAtOrDefault(active), kind) ?? "MCU";
            Change([.. blocks, new Ag32SoftIp(Unique(package.Descriptor.Id), kind, source, package.Descriptor.DefaultValue, "local")
                { Package = package }], blocks.Length);
            Graph.ScrollToEnd();
            return;
        }
        var bank = next.FindIndex(p => p.Kind == Ag32SoftIpKind.Registers);
        if (bank < 0)
        {
            if (next.Count == Ag32SoftIp.MaxInstances - 1 || HasManualBus)
            {
                Report("此模块需要一个 AHB 寄存器组，请确认总线空闲并留出两个模块位置。", true);
                return;
            }
            bank = next.Count;
            next.Add(new(Unique("regs"), Ag32SoftIpKind.Registers, "AHB", 1, "local"));
        }
        if (kind == Ag32SoftIpKind.Encoder)
        {
            var axis = new Ag32SoftIp(Unique("axis"), kind, "PAD", Initial(kind, "SAMPLES"), "position")
            {
                Channels = Initial(kind, "CHANNELS"),
                Divider = Initial(kind, "DIVIDER")
            };
            var used = next.Where(p => p.StatusBits().Any(s => axis.ReservesStatus(s.Bit)) ||
                p.Kind == Ag32SoftIpKind.Pwm && axis.ReservesStatus(p.PwmFaultBit)).Select(p => p.Name).ToArray();
            if (used.Length != 0)
            {
                Report($"编码器需要状态位 0–22。请先把 {string.Join("、", used)} 的输出移到 23–31 或 GPIO。", true);
                return;
            }
            next.Add(axis);
        }
        else
        {
            // 不接管用户已拉线的通用字，也不挤掉已有状态位。
            var access = package?.Access ?? Ag32AhbAccess.RW;
            if (!Ag32AhbMap.TryAllocate(next[bank], next, [access], kind == Ag32SoftIpKind.Pwm, out var slots, out var updated))
            {
                Report($"没有可独占的 {access} 字。请检查权限、位连线和 PWM 故障状态位。", true);
                return;
            }
            var word = slots[0];
            next[bank] = updated;
            next.Add(kind switch
            {
                Ag32SoftIpKind.Open when package != null => new(Unique(package.Descriptor.Id), kind, "MCU",
                    package.Descriptor.DefaultValue, "local")
                {
                    Word = word,
                    Package = package
                },
                Ag32SoftIpKind.Uart485 => DefaultUart(Unique("line"), word),
                Ag32SoftIpKind.Spi => DefaultSpi(Unique("bus"), word),
                Ag32SoftIpKind.OneWire => DefaultOneWire(Unique("sensor"), word),
                _ => new(Unique("drive"), kind, "off", Initial(kind, "SPAN"), "pads")
                {
                    Word = word,
                    Center = Initial(kind, "CENTER") != 0,
                    DeadTicks = Initial(kind, "DEAD")
                }
            });
        }
        Change(next.ToArray(), next.Count - 1);
        Graph.ScrollToEnd();
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (Enum.TryParse<Ag32SoftIpKind>((sender as Button)?.Tag as string, out var kind))

        {
            AddPackage(Ag32BuiltInIp.For(kind));
        }
    }

    private static int Initial(Ag32SoftIpKind kind, string parameter) =>
        Ag32BuiltInIp.For(kind).Layout!.Parameters.Single(p => p.Name == parameter).DefaultValue;

    private void AddDedicated(Ag32SoftIpKind kind)
    {
        if (blocks.Length >= Ag32SoftIp.MaxInstances)
        {
            return;
        }
        if (kind is Ag32SoftIpKind.Encoder or Ag32SoftIpKind.Pwm or Ag32SoftIpKind.Uart485 or Ag32SoftIpKind.Spi or Ag32SoftIpKind.OneWire)
        {
            AddPeripheral(kind);
            return;
        }
        var (prefix, parameter) = kind switch
        {
            Ag32SoftIpKind.Sync => ("sync", Initial(kind, "STAGES")),
            Ag32SoftIpKind.Debounce => ("filter", DefaultSamples()),
            Ag32SoftIpKind.Edge => ("event", Initial(kind, "MODE")),
            _ => ("regs", Initial(kind, "WORDS"))
        };
        var name = Enumerable.Range(1, Ag32SoftIp.MaxInstances).Select(i => prefix + i)
            .First(n => blocks.All(p => !p.Name.Equals(n, StringComparison.OrdinalIgnoreCase)));
        var bank = kind == Ag32SoftIpKind.Registers;
        var source = bank ? "AHB" : DefaultSignal(blocks.ElementAtOrDefault(active), kind) ?? "MCU";
        var free = StatusBits().FirstOrDefault(t => blocks.All(p => p.Target != t));
        var target = bank ? "local" : HasBank && free != null ? free : "gpio";
        Change([.. blocks, new(name, kind, source, parameter, target)], blocks.Length);
        Graph.ScrollToEnd();
    }

    private IEnumerable<string> StatusBits() => Enumerable.Range(0, 32).Where(i => !blocks.Any(p =>
        p.ReservesStatus(i) || p.Settings != null && p.StatusBits().Any(s => s.Bit == i)))
        .Select(i => "status." + i);

    private void Remove_Click(object sender, RoutedEventArgs e) => Change(blocks.Where((_, i) => i != active).ToArray(), active);
    private void Change(Ag32SoftIp[] next, int selected, bool keepField = false)
    {
        if (blocks.SequenceEqual(next))
        {
            return;
        }
        HideTools();
        undo.Push(new(blocks, active));
        redo.Clear();
        blocks = next;
        Refresh(selected, keepField);
    }

    // 多端口模块可能比整个视口还高。布局完成后从模块标题开始显示。
    private void ShowActiveModule()
    {
        var selected = active;
        Dispatcher.InvokeAsync(() =>
        {
            if (active == selected && selected >= 0 && selected < Rows.Children.Count)

            {
                Graph.ScrollToVerticalOffset(Rows.Children[selected].TranslatePoint(new Point(), Rows).Y - 9);
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void Restore(Stack<Draft> from, Stack<Draft> to)
    {
        if (!from.TryPop(out var previous))
        {
            return;
        }
        to.Push(new(blocks, active));
        blocks = previous.Blocks;
        Refresh(previous.Active);
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => Restore(undo, redo);
    private void Redo_Click(object sender, RoutedEventArgs e) => Restore(redo, undo);

    private void Replace(int index, Ag32SoftIp value, bool keepField = false)
    {
        var old = blocks[index];
        var next = blocks.ToArray();
        next[index] = value;
        // 只改写有唯一生产者的引用。名字编辑期间允许临时无效，应用前由引擎统一拒绝。
        if (old.Name != value.Name && blocks.Count(p => p.Name == old.Name) == 1)
        {
            string Rename(string source) => source.StartsWith(old.Name + ".", StringComparison.Ordinal)
                ? value.Name + source[old.Name.Length..] : source;
            for (var i = 0; i < next.Length; i++)

            {
                next[i] = next[i].Settings is { } config
                                    ? next[i] with
                                    {
                                        Settings = config with
                                        {
                                            Sources = [.. config.Sources.Select(Rename)]
                                        }
                                    }
                                    : next[i] with
                                    {
                                        Source = Rename(next[i].Source)
                                    };
            }
        }
        Change(next, index, keepField);
    }

    private void FieldChanged(object sender, TextChangedEventArgs e)
    {
        if (updating || blocks.Length == 0)
        {
            return;
        }
        var block = blocks[active];
        Replace(active, sender == InstanceName ? block with
        {
            Name = InstanceName.Text
        } :
            sender == DeadTime ? block with
            {
                DeadTicks = int.TryParse(DeadTime.Text, out var d) ? d : -1
            } :
            block with
            {
                Parameter = int.TryParse(Samples.Text, out var n) ? n : 0
            }, true);
    }

    private void EndpointChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || sender is not ComboBox { SelectedItem: Endpoint item })
        {
            return;
        }
        var block = blocks[active];
        Replace(active, sender == InputPicker ? block with
        {
            Source = item.Key
        } : block with
        {
            Target = item.Key
        });
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || Mode.SelectedIndex < 0)
        {
            return;
        }
        var p = blocks[active];
        var n = Modes(p.Kind)[Mode.SelectedIndex].Value;
        Replace(active, p.Kind switch
        {
            Ag32SoftIpKind.Encoder => p with { Channels = n },
            Ag32SoftIpKind.Pwm => p with { Center = n == 1 },
            Ag32SoftIpKind.Uart485 or Ag32SoftIpKind.Spi or Ag32SoftIpKind.OneWire => p with { Mode = n },
            Ag32SoftIpKind.Registers => Ag32AhbMap.Resize(p, n, blocks),
            _ => p with { Parameter = n }
        });
    }

    private static readonly int[] Divisors = [1, 16, 256, 4096];
    private void ChoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || Choice.SelectedIndex < 0)
        {
            return;
        }
        var p = blocks[active];
        if (p.Kind == Ag32SoftIpKind.Encoder)
        {
            Replace(active, p with
            {
                Divider = Divisors[Choice.SelectedIndex]
            });
        }
        else
        {
            AssignWord(p with
            {
                Word = Choice.SelectedIndex
            }, Choice.SelectedIndex, p.Package?.Access ?? Ag32AhbAccess.RW);
        }
    }

    private void Refresh(int selected, bool keepField = false)
    {
        updating = true;
        try
        {
            if (active != selected)
            {
                PropertiesScroll.ScrollToTop();
            }
            active = Math.Clamp(selected, 0, Math.Max(0, blocks.Length - 1));
            Undo.IsEnabled = undo.Count > 0;
            Redo.IsEnabled = redo.Count > 0;
            ShowPalette.IsEnabled = Library.IsEnabled = ImportPackage.IsEnabled = Palette.IsEnabled = blocks.Length < Ag32SoftIp.MaxInstances;
            ShowExamples.IsEnabled = Example.IsEnabled = blocks.Length == 0 && !HasManualBus;
            Interlock.IsEnabled = Handshake.IsEnabled = Example.IsEnabled;
            SharedExample.IsEnabled = PeakExample.IsEnabled = OpenExample.IsEnabled = OneWireExample.IsEnabled = SerialExample.IsEnabled = MotionExample.IsEnabled = Example.IsEnabled;
            var canAdd = !HasManualBus && (HasBank || blocks.Length < Ag32SoftIp.MaxInstances - 1);
            AddEncoder.IsEnabled = canAdd && blocks.All(p => p.Kind != Ag32SoftIpKind.Encoder);
            AddOneWire.IsEnabled = AddSpi.IsEnabled = AddUart.IsEnabled = AddPwm.IsEnabled = canAdd && blocks.SelectMany(p => p.WordIndices).Count() < Ag32AhbMap.MaxWords;
            AddBank.IsEnabled = !HasBank && !HasManualBus;
            Inspector.Visibility = blocks.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (blocks.Length > 0)
            {
                Inspect(blocks[active], keepField);
            }
            var showExample = Example.IsEnabled;
            FirstIp.Visibility = showExample ? Visibility.Visible : Visibility.Collapsed;
            Workspace.Visibility = GraphSplitter.Visibility = showExample ? Visibility.Collapsed : Visibility.Visible;
            GraphRow.MinHeight = showExample ? 0 : 146;
            if (showExample)
            {
                GraphRow.Height = new GridLength(0);
            }
            else if (GraphRow.Height.Value == 0)
            {
                GraphRow.Height = new GridLength(4, GridUnitType.Star);
            }
            InspectorColumn.Width = blocks.Length == 0 ? new GridLength(0) : new GridLength(348);
            if (!keepField || terminals.Count != blocks.Length)
            {
                DrawRows();
            }
            QueuePreview(keepField);
        }
        finally
        {
            updating = false;
            StateChanged?.Invoke();
        }
    }

    private void ShowPreview(Ag32SoftIpPreview preview)
    {
        Header.Text = preview.Header;
        Verilog.Text = preview.Verilog;
        Manifest.Text = preview.Manifest;
        RegisterView.Text = preview.Registers;
        ShowBudget(preview.Estimate);
        ShowSelectedEstimate(preview);
        Apply.IsEnabled = snapshot.Interconnect!.NeedsIpRefresh || !blocks.SequenceEqual(Original) || !links.SequenceEqual(snapshot.Interconnect.Links);
        if (packageCheck != null)
        {
            return;
        }
        if (snapshot.Interconnect.NeedsIpRefresh)
        {
            var unsafePwm = snapshot.Interconnect.UnsafePwm;
            Report(unsafePwm ? "旧版 PWM 存在综合输出异常风险。请应用 IP 与连线，更新生成区后重新编译。" :
                "此工程使用旧版轻量 IP。选择“应用 IP 与连线”可更新逻辑模板，保留原有参数和接线。", unsafePwm);
            return;
        }
        var extra = blocks.Any(p => p.UsesPads) ? "封装脚分配见端口清单。应用后请在引脚分配中补齐未绑定项。" :
            !Palette.IsEnabled ? "已达到模块数量上限。" :
            HasManualBus ? "手写 mem_ahb 已占用总线。" : "应用时一并保存当前片内连线。";
        var bank = blocks.FirstOrDefault(p => p.Kind == Ag32SoftIpKind.Registers);
        var usage = bank == null ? "" : $"  ·  AHB {bank.Parameter}/{Ag32AhbMap.MaxWords} 字";
        Report($"SYSCLK {snapshot.Clocks.SysMhz} MHz  ·  {blocks.Length} 个模块{usage}  ·  {preview.Links.Sum(p => p.Width)} 位片内 GPIO。{extra}");
    }

    private void ShowSelectedEstimate(Ag32SoftIpPreview preview)
    {
        if (blocks.ElementAtOrDefault(active) is { } current &&
            preview.InstanceEstimates.TryGetValue(current.Name, out var cost) && cost.Unknown == 0)
        {
            PackageInfo.Text += $" · 预估 {cost.Lut} LUT / {cost.M9k} M9K";
            PackageInfo.ToolTip = current.Kind == Ag32SoftIpKind.Pwm ? "相同周期和对齐模式的共享时基只计入第一路。" :
                "按当前参数和接线估算，实际用量请查看布局报告。";
            RunSelfTest.IsEnabled = true;
        }
    }

    private void Inspect(Ag32SoftIp p, bool keepField)
    {
        PackageInfo.ToolTip = null;
        var definition = p.Definition.Descriptor;
        TitleLine.Text = definition.Title;
        PackageTools.Visibility = definition.FormatVersion == 3 ? Visibility.Visible : Visibility.Collapsed;
        PackageInfo.Text = $"{definition.Id} · {definition.Version} · 格式 {definition.FormatVersion}";
        RunSelfTest.IsEnabled = false;
        var bank = p.Kind == Ag32SoftIpKind.Registers;
        var numeric = p.Kind is Ag32SoftIpKind.Debounce or Ag32SoftIpKind.Open;
        var encoder = p.Kind == Ag32SoftIpKind.Encoder;
        var pwm = p.Kind == Ag32SoftIpKind.Pwm;
        var peripheral = encoder || p.OwnsWord && p.Package == null;
        ShowMap(p, keepField);
        ShowSerial(p, keepField);
        ParameterFields.Visibility = p.Settings == null ? Visibility.Visible : Visibility.Collapsed;
        if (p.Settings != null)
        {
            Routing.Visibility = MotionFields.Visibility = Visibility.Collapsed;
            if (!keepField)
            {
                InstanceName.Text = p.Name;
            }
            ShowMulti(p, keepField);
            return;
        }
        MultiFields.Children.Clear();
        if (!keepField)
        {
            InstanceName.Text = p.Name;
            Samples.Text = p.Parameter.ToString();
            DeadTime.Text = p.DeadTicks.ToString();
        }
        var wire = p.Kind == Ag32SoftIpKind.OneWire;
        Routing.Visibility = bank || wire ? Visibility.Collapsed : Visibility.Visible;
        if (!bank && !wire)
        {
            InputLabel.Text = p.IsSerial ? (p.Kind == Ag32SoftIpKind.Spi ? "MISO 输入" : "RX 输入") :
                pwm ? "故障关断输入 · 高有效" : encoder ? "A/B 输入来源" : "输入来源";
            OutputLabel.Visibility = OutputPicker.Visibility = encoder ? Visibility.Collapsed : Visibility.Visible;
            var inputs = new List<string> { p.IsSerial ? "PAD" : pwm ? "off" : "MCU" };
            if (encoder)
            {
                inputs.Add("PAD");
            }
            if (p.Kind == Ag32SoftIpKind.Sync)
            {
                inputs.Add("PAD");
                inputs.AddRange(snapshot.VerilogPorts.Where(port => !port.IsBus && port.Direction == "INPUT" &&
                    !Original.Any(ip => ip.Input == port.Name || ip.Ack == port.Name ||
                        (ip.IsSerial || ip.Kind == Ag32SoftIpKind.Encoder) && port.Name.StartsWith(ip.Pin(""), StringComparison.Ordinal))).Select(port => "port." + port.Name));
            }
            if (!encoder)
            {
                inputs.AddRange(blocks.Where((_, i) => active != i).SelectMany(b => Compatible(b, 1)));
            }
            var outputs = new List<string> { peripheral ? "pads" : "gpio" };
            if (p.Kind != Ag32SoftIpKind.Edge)
            {
                outputs.Add("local");
            }
            if (HasBank && !peripheral)

            {
                outputs.AddRange(StatusBits().Where(bit => bit == p.Target || blocks.All(other => other.Target != bit)));
            }
            Fill(InputPicker, inputs, p.Source);
            Fill(OutputPicker, outputs, p.Target, p.Kind);
        }
        ParameterLabel.Text = p.Package?.Descriptor is { } d ? $"{d.Parameter} · {d.Minimum}–{d.Maximum}" : ParameterName(p.Kind);
        Mode.Visibility = numeric ? Visibility.Collapsed : Visibility.Visible;
        Samples.Visibility = numeric || peripheral && !wire ? Visibility.Visible : Visibility.Collapsed;
        CountWidth.Width = new GridLength(peripheral && !wire ? 1.2 : 0, GridUnitType.Star);
        DeadWidth.Width = new GridLength(peripheral && p.OwnsWord && !wire ? 1.2 : 0, GridUnitType.Star);
        Grid.SetColumn(Samples, peripheral ? 1 : 0);
        Samples.Margin = new Thickness(peripheral ? 8 : 0, 0, 0, 0);
        CountLabel.Visibility = peripheral && !wire ? Visibility.Visible : Visibility.Collapsed;
        MotionFields.Visibility = encoder || p.OwnsWord ? Visibility.Visible : Visibility.Collapsed;
        if (encoder || p.OwnsWord)
        {
            CountLabel.Text = p.IsSerial ? (p.Kind == Ag32SoftIpKind.Spi ? "帧长 · 1–24 位" : "每位 · 16–65535 拍") :
                encoder ? "稳定采样 · 2–256 次" : (p.Center ? "半周期" : "周期") + " · 8–65535 拍";
            ChoiceLabel.Text = encoder ? "采样分频" : "AHB 寄存器 · 独占";
            Blanking.Visibility = DeadTime.Visibility = pwm ? Visibility.Visible : Visibility.Collapsed;
            Choice.ItemsSource = encoder ? Divisors.Select(n => "SYSCLK / " + n) : WordChoices();
            Choice.SelectedIndex = encoder ? Array.IndexOf(Divisors, p.Divider) : p.Word;
        }
        if (!numeric)
        {
            var modes = Modes(p.Kind);
            Mode.ItemsSource = modes.Select(m => m.Label);
            var selected = encoder ? p.Channels : pwm ? (p.Center ? 1 : 0) : p.IsSerial ? p.Mode : p.Parameter;
            Mode.SelectedIndex = Array.FindIndex(modes, m => m.Value == selected);
        }
        Help.Text = Description(p, snapshot.Clocks.SysMhz);
    }

    private static void Fill(ComboBox picker, List<string> items, string value, Ag32SoftIpKind? kind = null, int width = 1)
    {
        if (!items.Contains(value))
        {
            items.Add(value);
        }
        picker.ItemsSource = items.Select(key => new Endpoint(key, kind, width)).ToArray();
        picker.SelectedIndex = items.IndexOf(value);
    }

    internal void Report(string message, bool error = false)
    {
        Message.Text = message;
        Message.SetResourceReference(ForegroundProperty, error ? "DiagnosticError" : "Muted");
    }

    private async void Apply_Click(object sender, RoutedEventArgs e) => await ApplyDraftAsync();

    internal Func<bool>? CheckPendingPort
    {
        get; init;
    }

    internal async Task ApplyDraftAsync()
    {
        if (Busy || InDetail)
        {
            return;
        }
        // 快捷键可能早于最后一次输入的防抖。只提交按键当时的草稿，切页或继续编辑都不代为保存。
        var requested = PreviewReady;
        await requested;
        if (requested != PreviewReady || Busy || InDetail || !IsVisible || !Apply.IsEnabled || CheckPendingPort?.Invoke() == true)
        {
            return;
        }
        saving = true;
        IsEnabled = false;
        try
        {
            Report("正在校验 VE、顶层端口并生成接口…");
            await save(blocks);
        }
        catch (Exception ex)
        {
            Report(ex.ToString(), true);
        }
        finally
        {
            saving = false;
            IsEnabled = true;
        }
    }
}
