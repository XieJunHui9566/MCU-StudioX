namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;

public partial class Ag32InterconnectView : UserControl
{
    private readonly Ag32PinPlanSnapshot snapshot;
    private readonly Ag32InterconnectPlan plan;
    private readonly Dictionary<string, string> external = new(StringComparer.Ordinal);
    private readonly Stack<Ag32InterconnectLink[]> undo = new();
    private readonly Stack<Ag32InterconnectLink[]> redo = new();
    private bool pickedStart;
    private bool validDraft;
    private string notice = "";
    private readonly Func<Ag32InterconnectLink[], Ag32SoftIp[]?, Task> save;
    private readonly Ag32InterconnectSources? sources;
    internal event Action<Ag32SignalLocation>? SourceRequested;
    private readonly bool editable;
    private bool refreshing;
    private bool saving;
    private bool pending;
    private Point? dragStart;
    internal Ag32InterconnectLink[] Links
    {
        get; private set;
    }

    private sealed record Terminal(string Label, string Detail, Ag32VerilogPort? Port = null, Ag32InternalWire? Manual = null)
    {
        public override string ToString() => Label + " · " + Detail;
    }

    private string? SelectedGpio => (Bits.SelectedItem as Terminal)?.Label;
    private Terminal? Selected => Ports.SelectedItem as Terminal;
    private Ag32InterconnectLink? SelectedLink => Links.FirstOrDefault(link => link.Port.Name == Selected?.Port?.Name);

    internal Ag32InterconnectView(Ag32PinPlanSnapshot model, Func<Ag32InterconnectLink[], Ag32SoftIp[]?, Task> apply,
        Ag32InterconnectSources? locations = null)
    {
        InitializeComponent();
        snapshot = model;
        save = apply;
        sources = locations;
        plan = model.Interconnect ?? new([], new Dictionary<string, string>(), [], [], [], false);
        Links = plan.Links;
        editable = model.CanEdit && model.Interconnect is not null;
        IpTab.ToolTip = "轻量 IP 和 GPIO 连线共用一份草稿，应用时一起生成接口。";
        IpTab.IsEnabled = editable;
        UpdateDraftState();
        StartNew.Visibility = editable && plan.CanDeclare ? Visibility.Visible : Visibility.Collapsed;
        ShowNew(editable && plan.CanDeclare && Links.Length == 0 && plan.Manual.Length == 0 &&
            plan.Ips.Length == 0 && !model.VerilogPorts.Any(p => p.Direction is "INPUT" or "OUTPUT"));
        WidthPicker.ItemsSource = Enumerable.Range(1, 8);
        WidthPicker.SelectedIndex = 0;
        var functions = model.Functions.ToDictionary(f => f.Name, StringComparer.Ordinal);
        foreach (var pin in model.Assignments)
        {
            var used = functions.GetValueOrDefault(pin.Function)?.SharedGpio ?? pin.Function.Split('[')[0];
            external[used] = $"PIN_{pin.PinNumber} · {pin.Function}";
        }
        SystemSignals.Text = string.Join(Environment.NewLine, plan.SystemPorts.Select(name => name switch
        {
            "sys_clock" => "sys_clock    系统时钟 · SYSCLK",
            "bus_clock" => "bus_clock    总线时钟 · BUSCLK",
            "resetn" => "resetn       系统复位 · 低电平有效",
            "stop" => "stop         MCU 停止控制",
            _ => name + "    厂商内部接口"
        }));
        refreshing = true;
        Bank.ItemsSource = model.Functions.Where(f => !f.IsVerilog && f.SharedGpio == f.Name)
            .Select(f => f.Name.Split('_')[0]).Distinct().OrderBy(s => s.Length).ThenBy(s => s).ToArray();
        Bank.SelectedItem = (Links.FirstOrDefault()?.Gpio ?? plan.Manual.FirstOrDefault()?.Gpio)?.Split('_')[0];
        if (Bank.SelectedIndex < 0)
        {
            Bank.SelectedIndex = 0;
        }
        refreshing = false;
        Body.SizeChanged += SizeWorkspace;
        BankTitle.SizeChanged += SizeWorkspace;
        RefreshDraft();
        if (plan.Manual.Length > 0 && Links.Length == 0)
        {
            SourceTab.IsSelected = true;
            SetPreview(true);
        }
        Wires.Loaded += (_, _) => QueueWires();
        Board.IsVisibleChanged += (_, _) => QueueWires();
    }

    private void Workspace_Changed(object sender, SizeChangedEventArgs e)
    {
        // 滚动到接口预览时仍能直接收起。窄栏与大字下给诊断和操作各留一行。
        CommandBar.MaxHeight = Math.Max(FontSize * 2.6, e.NewSize.Height * .32);
        DockPanel.SetDock(Actions, e.NewSize.Width < FontSize * 38 ? Dock.Top : Dock.Right);
    }

    private void SizeWorkspace(object sender, SizeChangedEventArgs e)
    {
        // 八个位在同一画布中展示。大字体优先滚动外层工作区，底部应用按钮保持可见。
        var bankHeight = BankTitle.ActualHeight + 12 + 8 * Math.Ceiling(FontSize * 1.48 + 10);
        Board.Height = Math.Max(bankHeight, Body.ActualHeight * .422);
        Preview.Height = Math.Max(70 + FontSize * 7.5, Body.ActualHeight * .255);
    }

    private static string PortLabel(Ag32VerilogPort port) => port.IsBus ? $"{port.Name}[{port.Left}:{port.Right}]" : port.Name;
    private static string Describe(Ag32InterconnectLink link) =>
        link.Gpio + (link.Width == 1 ? "" : $" 至 {link.Gpio[..^1]}{link.Gpio[^1] - '0' + link.Width - 1}") +
        $"  {(link.ToLogic ? "→" : "←")}  {PortLabel(link.Port)}  ·  {link.Function}" +
        (link.ToLogic ? $"  ·  启动值 {link.Initial}  ·  " + (link.RegisterWrite ? "SYSCLK 寄存 1 拍" : "组合直连") : "");

    private void Bank_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshing && Bank.SelectedItem is string)
        {
            RefreshTerminals(keepPort: false);
            if (editable && validDraft)
            {
                Report(notice);
            }
        }
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (refreshing || Bank.SelectedItem is not string)
        {
            return;
        }
        RefreshTerminals();
        if (Search.Text.Trim().Length > 0 && Ports.Items.Count == 1 && Location(Selected) is { } gpio && gpio != SelectedGpio)

        {
            Locate_Click(sender, e);
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) => Search.Clear();

    private Ag32InterconnectLink? AtBit(string gpio) => Links.FirstOrDefault(l => l.Bank == gpio.Split('_')[0] &&
        gpio[^1] >= l.Gpio[^1] && gpio[^1] < l.Gpio[^1] + l.Width);

    private string? Location(Terminal? terminal) => terminal?.Manual?.Gpio ??
        Links.FirstOrDefault(l => l.Port.Name == terminal?.Port?.Name)?.Gpio;

    private void RefreshTerminals(string? active = null, bool keepPort = true, string? start = null)
    {
        refreshing = true;
        try
        {
            var selected = active ?? (keepPort ? Selected?.Port?.Name ?? Selected?.Manual?.Signal : null);
            var group = Bank.SelectedItem + "_";
            var bits = snapshot.Functions.Where(f => !f.IsVerilog && f.Name == f.SharedGpio && f.Name.StartsWith(group, StringComparison.Ordinal))
                .OrderBy(f => f.Name).Select(f =>
                {
                    var used = external.GetValueOrDefault(f.Name) ?? plan.Manual.FirstOrDefault(w => w.Gpio == f.Name)?.Signal;
                    if (AtBit(f.Name) is { } link)

                    {
                        used = link.Signal(f.Name[^1] - link.Gpio[^1]);
                    }
                    return new Terminal(f.Name, used ?? "可用");
                }).ToArray();
            Bits.ItemsSource = bits;
            BankTitle.Text = $"MCU · {Bank.SelectedItem}   余 {bits.Count(b => b.Detail == "可用")} / {bits.Length} 位";
            var manual = plan.Manual.Select(w => new Terminal(w.Signal, $"手写 · {w.Gpio}", Manual: w));
            var ports = snapshot.VerilogPorts.Concat(Links.Select(l => l.Port)).DistinctBy(p => p.Name)
                .Where(p => !plan.BoundPorts.Contains(p.Name))
                .Select(p =>
                {
                    var text = p.Direction switch
                    {
                        "INPUT" => "写入 →",
                        "OUTPUT" => "← 读取",
                        _ => "双向 · 只读"
                    };
                    var wire = Links.FirstOrDefault(l => l.Port.Name == p.Name);
                    if (wire is not null)

                    {
                        text += (wire.RegisterWrite ? " 1 拍" : "") + "   " + wire.Gpio + (wire.Width > 1 ? "–" + (wire.Offset + wire.Width - 1) : "");
                    }
                    return new Terminal(PortLabel(p), external.GetValueOrDefault(p.Name) ?? text, p);
                });
            var search = Search.Text.Trim();
            var all = manual.Concat(ports)
                .Where(t => t.ToString().Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    (t.Port is { } p && Links.Any(l => l.Port.Name == p.Name && Enumerable.Range(0, l.Width)
                        .Any(i => l.Bit(i).Contains(search, StringComparison.OrdinalIgnoreCase)))))
                .OrderBy(t => Location(t) is { } g ? g.StartsWith(group, StringComparison.Ordinal) ? g[^1] - '0' : 10 : 9)
                .ToArray();
            Ports.ItemsSource = all;
            PortTitle.Text = $"FPGA · user_logic   {all.Length} 个端口";
            Ports.SelectedItem = all.FirstOrDefault(t => (t.Port?.Name ?? t.Manual?.Signal) == selected) ?? all.FirstOrDefault();
            pickedStart = start is not null;
            Bits.SelectedItem = bits.FirstOrDefault(b => b.Label == (start ?? Location(Selected))) ??
                bits.FirstOrDefault(b => b.Detail == "可用") ?? bits.FirstOrDefault();
            if (Ports.SelectedItem is not null)
            {
                Ports.ScrollIntoView(Ports.SelectedItem);
            }
            if (Bits.SelectedItem is not null)
            {
                Bits.ScrollIntoView(Bits.SelectedItem);
            }
        }
        finally
        {
            refreshing = false;
        }
        SelectTerminal();
    }

    private void Selection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing)
        {
            return;
        }
        if (sender == Ports)
        {
            if (!pickedStart && Location(Selected) is { } gpio && Bits.Items.OfType<Terminal>().FirstOrDefault(b => b.Label == gpio) is { } row)
            {
                refreshing = true;
                Bits.SelectedItem = row;
                Bits.ScrollIntoView(row);
                refreshing = false;
            }
            SelectTerminal();
        }
        else
        {
            pickedStart = true;
            UpdateButtons();
            if (editable && validDraft && SelectedGpio is not null && AddPanel.Visibility != Visibility.Visible)
            {
                Report($"待选起点 {SelectedGpio} · 选择端口后点击连接，或直接拖到目标端口。");
            }
        }
    }

    private void SelectTerminal()
    {
        var link = SelectedLink;
        Initial.Text = (link?.Initial ?? 0).ToString();
        ResetBits();
        if (editable && validDraft)
        {
            Report(notice);
        }
        Selection.Text = Selected?.Manual is { } wire
            ? $"{wire.Function} ↔ {wire.Signal} · 手写连线，保留原文。_out_data 和 _out_en 来自 MCU，_in 返回 MCU。"
            : link is not null ? $"{PortLabel(link.Port)}  ·  " + (link.ToLogic
                ? $"MCU 写入  {link.Function}(1);  →  FPGA 输入  ·  启动值 {link.Initial}  ·  " + (link.RegisterWrite ? "SYSCLK 寄存 1 拍" : "组合直连")
                : $"FPGA 输出  →  MCU 读取  {link.Function}()  ·  请在 user_logic.v 中驱动输出") : Selected?.Port is { } p
                ? $"{PortLabel(p)} · {p.Signals.Count()} 位 · {(p.Direction == "INPUT" ? "MCU 写入 · 新连线默认 SYSCLK 寄存 1 拍" : p.Direction == "OUTPUT" ? "MCU 读取" : "双向端口需手写")}"
                : Search.Text.Trim().Length > 0 ? "没有匹配的端口，请调整筛选条件。" :
                "未找到可分配端口。可新建端口，或在 user_logic.v 中声明后重新打开。";
        if (QuickRoute.Visibility == Visibility.Visible)
        {
            ShowPortExample();
        }
        UpdateButtons();
        UpdatePreview();
        QueueWires();
    }

    private void ShowReferences(Ag32SignalLocation[] matches)
    {
        References.ItemsSource = matches;
        if (matches.Length > 0)
        {
            References.SelectedIndex = 0;
        }
        OpenMatch.IsEnabled = matches.Length > 0 && Links.SequenceEqual(plan.Links);
        SourceHint.Text = matches.Length == 0 ? "当前信号在已保存的入口、系统头、VE 和顶层中没有直接引用。" :
            $"已保存文件的文本匹配 · {matches.Length} 处（最多 100 处）" + (OpenMatch.IsEnabled ? "" : " · 应用草稿后可以跳转");
    }

    private void OpenMatch_Click(object sender, RoutedEventArgs e)
    {
        if (!OpenMatch.IsEnabled || References.SelectedItem is not Ag32SignalLocation match)
        {
            return;
        }
        SourceRequested?.Invoke(match);
    }

    private void UpdateButtons()
    {
        var port = Selected?.Port;
        var link = SelectedLink;
        var canConnect = editable && port?.Direction is "INPUT" or "OUTPUT" && !external.ContainsKey(port.Name);
        Initial.IsEnabled = canConnect && port?.Direction == "INPUT";
        FindButton.IsEnabled = canConnect;
        ConnectButton.IsEnabled = canConnect && SelectedGpio is not null;
        var creating = AddPanel.Visibility == Visibility.Visible;
        var move = link != null && pickedStart && SelectedGpio != link.Gpio;
        var showOptions = Options.Visibility == Visibility.Visible;
        AutoConnect.Visibility = !creating && canConnect && link == null ? Visibility.Visible : Visibility.Collapsed;
        ConnectButton.Visibility = !creating && canConnect && (move || showOptions && port?.Direction == "INPUT" ||
            link == null && pickedStart) ? Visibility.Visible : Visibility.Collapsed;
        ConnectButton.Content = link is null ? "连接选中位" : move ? "改接" : "更新启动值";
        RemoveButton.Visibility = !creating && editable && link != null ? Visibility.Visible : Visibility.Collapsed;
        More.Visibility = !creating && (canConnect || Location(Selected) != null) ? Visibility.Visible : Visibility.Collapsed;
        if (More.Visibility == Visibility.Collapsed)
        {
            Options.Visibility = Visibility.Collapsed;
        }
        More.Content = Options.Visibility == Visibility.Visible ? "收起选项" : "连线选项";
        Guide.Text = creating ? "片内连线不占用封装脚。" :
            Selected?.Manual != null ? "手写连线可在「接口预览」中查看源码。" :
            !editable ? "当前工程只读" :
            move ? "确认两端后点「改接」，也可直接拖线。" :
            link != null ? "选中连线查看用法，拖动可改接。" :
            canConnect ? "选择右侧端口后点「自动连接」，或从左侧拖线。" :
            Search.Text.Length != 0 ? "试试清除筛选。" :
            plan.CanDeclare ? "点「新建连线」创建 FPGA 端口。" : "请先在 user_logic.v 声明端口。";
        RemoveButton.IsEnabled = editable && link is not null;
        ClockMode.Visibility = editable && link?.ToLogic == true ? Visibility.Visible : Visibility.Collapsed;
        ClockMode.Content = link?.RegisterWrite == true ? "改为组合直连" : "改为寄存 1 拍";
        LocateButton.IsEnabled = Location(Selected) is not null;
        UndoButton.IsEnabled = undo.Count > 0;
        RedoButton.IsEnabled = redo.Count > 0;
    }

    private void Locate_Click(object sender, RoutedEventArgs e)
    {
        if (Location(Selected) is not { } gpio)
        {
            return;
        }
        PickRange(gpio);
        pickedStart = false;
    }

    private void Find_Click(object sender, RoutedEventArgs e)
    {
        var width = sender == FindNewButton ? WidthPicker.SelectedIndex + 1 : Selected?.Port?.Signals.Count() ?? 0;
        var gpio = Ag32PinPlanningService.FindInterconnectSpace(snapshot, Links, Bank.SelectedItem as string, width);
        if (gpio is null)
        {
            Report(width > 8 ? "片内互联只支持 1–8 位端口。" : $"当前没有连续 {width} 位的空闲区域。已有连线已保留。", true);
            return;
        }
        PickRange(gpio);
        if (sender == FindNewButton)
        {
            PickManually.IsChecked = true;
        }
        Report($"已选中 {gpio} 起的 {width} 个空位。确认后点击“{(sender == FindNewButton ? "添加到草稿" : ConnectButton.Content)}”。");
    }

    private void PickRange(string gpio)
    {
        refreshing = true;
        Bank.SelectedItem = gpio.Split('_')[0];
        refreshing = false;
        var initial = Initial.Text;
        RefreshTerminals(start: gpio);
        Initial.Text = initial;
    }

    private void RefreshDraft(string? active = null)
    {
        refreshing = true;
        if (active is not null)
        {
            Search.Clear();
            if (Links.FirstOrDefault(l => l.Port.Name == active) is { } target)
            {
                Bank.SelectedItem = target.Bank;
            }
        }
        refreshing = false;
        validDraft = false;
        RefreshTerminals(active);
        DirectionHint();
        UpdateDraftState();
        ApplyButton.IsEnabled = false;
        var diff = plan.Links.Except(Links).Select(l => "−  " + Describe(l))
            .Concat(Links.Except(plan.Links).Select(l => "+  " + Describe(l)))
            .Concat(Links.Intersect(plan.Links).Select(l => "   " + Describe(l)))
            .Concat(plan.Manual.Select(m => $"手写   {m.Function} ↔ {m.Signal}   ·   保留原文"));
        Changes.Text = string.Join(Environment.NewLine, diff.DefaultIfEmpty("尚未连接片内信号"));
        CCode.Text = Verilog.Text = Mapping.Text = "";
        if (!editable)
        {
            Report("只读 · " + string.Join(Environment.NewLine, snapshot.Diagnostics), true);
            return;
        }
        try
        {
            var preview = Ag32PinPlanningService.PreviewInterconnect(snapshot, Links);
            CCode.Text = "// StudioX_System.h\n" + preview.Header + "\n// StudioX_System.c\n" + preview.Initialization;
            Verilog.Text = (preview.Declarations.Length == 0 ? "" : "// 插入 logic/user_logic.v 的端口声明\n" +
                preview.Declarations + "\n") + "// 生成顶层中的连接片段\n" + preview.Adapter;
            Mapping.Text = preview.Mapping;
            validDraft = true;
            ApplyButton.IsEnabled = HasChanges;
            var change = preview.Declarations.Length > 0 ? "将向 user_logic.v 添加端口声明。" :
                plan.Links.Except(Links).Any() ? "已保存的端口声明会保留。" : "";
            notice = HasChanges ? $"草稿 · {Links.Length} 条连线。{change}确认后点「应用并生成」。" :
                plan.Ips.Length > 0 ? $"{plan.Ips.Length} 个模块 · 点击「轻量 IP」修改模块和接线。" :
                Links.Length + plan.Manual.Length == 0 ? "先选数据方向，再填端口名。也可以切到「轻量 IP」载入示例。" :
                $"{Links.Length} 条连线 · {plan.Manual.Length} 条手写。跨时钟的单比特电平可用同步块，多位数据需握手。";
            Report(this.notice);
        }
        catch (StudioXException ex)
        {
            notice = ex.Message;
            Report(notice, true);
        }
    }

    private void Report(string text, bool error = false)
    {
        Message.SetResourceReference(ForegroundProperty, error ? "DiagnosticError" : "Muted");
        Message.Text = text;
    }

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        // 切换到别组的已连接端口时，左侧可能仍选着本组空位。仅明确选了新起点才改接。
        if (Selected?.Port is { } p)
        {
            Connect(p, existing: pickedStart ? null : SelectedLink?.Gpio);
        }
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (!editable || !plan.CanDeclare)
        {
            return;
        }
        var name = PortName.Text.Trim();
        if (name.Length == 0)
        {
            Report("请填写 FPGA 端口名，例如 enable 或 ready。", true);
            PortName.Focus();
            return;
        }
        if (snapshot.VerilogPorts.Any(p => p.Name == name) || Links.Any(l => l.Port.Name == name))
        {
            Report("端口已存在，请选择对应端口连接。", true);
            return;
        }
        var port = new Ag32VerilogPort(name, Direction.SelectedIndex == 0 ? "INPUT" : "OUTPUT", WidthPicker.SelectedIndex, 0);
        if (Connect(port, NewInitial.Text, NewRegister.IsChecked == true, automatic: PickManually.IsChecked != true))
        {
            PortName.Clear();
            NewInitial.Text = "0";
            ShowNew(false);
            PickManually.IsChecked = false;
            SelectTerminal();
            Body.ScrollToTop();
        }
    }

    private Ag32InterconnectLink[] Propose(Ag32VerilogPort port, string gpio, string initial, bool? register = null)
    {
        var value = 0;
        if (port.Direction == "INPUT" && !int.TryParse(initial, out value))

        {
            throw new StudioXException("AG32_INTERCONNECT", "启动值应为十进制整数。");
        }
        var index = Array.FindIndex(Links, l => l.Port.Name == port.Name);
        var updated = new Ag32InterconnectLink(gpio, port, value)
        {
            RegisterWrite = port.Direction == "INPUT" && (register ?? (index < 0 || Links[index].RegisterWrite))
        };
        var proposed = index < 0 ? Links.Append(updated).ToArray() : Links.ToArray();
        if (index >= 0)
        {
            proposed[index] = updated;
        }
        Ag32PinPlanningService.ValidateInterconnect(snapshot, proposed);
        return proposed;
    }

    private bool Connect(Ag32VerilogPort port, string? initial = null, bool? register = null, bool automatic = false,
        string? existing = null)
    {
        if (!editable)
        {
            return false;
        }
        var width = port.Signals.Count();
        var gpio = automatic ? Ag32PinPlanningService.FindInterconnectSpace(snapshot, Links, Bank.SelectedItem as string, width) : existing ?? SelectedGpio;
        if (gpio == null)
        {
            Report(width > 8 ? "片内互联只支持 1–8 位端口。" : $"没有连续 {width} 位空位，已有连线已保留。", true);
            return false;
        }
        try
        {
            Change(Propose(port, gpio, initial ?? Initial.Text, register), port.Name);
        }
        catch (StudioXException ex)
        {
            Report(ex.Message, true);
            return false;
        }
        return true;
    }

    private void ClockMode_Click(object sender, RoutedEventArgs e)
    {
        if (!editable || SelectedLink is not { ToLogic: true } link)
        {
            return;
        }
        try
        {
            Change(Propose(link.Port, link.Gpio, Initial.Text, !link.RegisterWrite), link.Port.Name);
        }
        catch (StudioXException ex)
        {
            Report(ex.Message, true);
        }
    }

    private void Change(Ag32InterconnectLink[] next, string active)
    {
        if (!Links.SequenceEqual(next))
        {
            undo.Push(Links);
            redo.Clear();
            Links = next;
        }
        RefreshDraft(active);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (editable && SelectedLink is { } link)
        {
            Change(Links.Where(l => l != link).ToArray(), link.Port.Name);
        }
    }

    private void Restore(Stack<Ag32InterconnectLink[]> from, Stack<Ag32InterconnectLink[]> to)
    {
        if (!from.TryPop(out var next))
        {
            return;
        }
        var changed = next.Except(Links).FirstOrDefault() ?? Links.Except(next).FirstOrDefault();
        to.Push(Links);
        Links = next;
        RefreshDraft(changed?.Port.Name);
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => Restore(undo, redo);
    private void Redo_Click(object sender, RoutedEventArgs e) => Restore(redo, undo);

    private void View_KeyDown(object sender, KeyEventArgs e)
    {
        if (saving || !GpioTab.IsSelected || !Pages.IsEnabled || Keyboard.FocusedElement is TextBox { IsReadOnly: false })
        {
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Z or Key.Y)
        {
            if (e.Key == Key.Z)
            {
                Restore(undo, redo);
            }
            else
            {
                Restore(redo, undo);
            }
        }
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.Delete && Ports.IsKeyboardFocusWithin)

        {
            Remove_Click(sender, e);
        }
        else if (editable && Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.Delete && Bits.IsKeyboardFocusWithin &&
                 SelectedGpio is { } bit && AtBit(bit) is { } link)

        {
            Change(Links.Where(l => l != link).ToArray(), link.Port.Name);
        }
        else if (e.Key == Key.Enter && References.IsKeyboardFocusWithin)
        {
            OpenMatch_Click(sender, e);
        }
        else
        {
            return;
        }
        e.Handled = true;
    }

    internal Func<Ag32SoftIp, Ag32SoftIp[], Task<StudioX.Engine.Hdl.HdlWaveform>>? SelfTest
    {
        get; init;
    }
    internal Func<Ag32IpPackage, Ag32SoftIp[]?, IProgress<string>, CancellationToken, Task<int>>? CheckPackage
    {
        get; init;
    }
    internal Ag32IpLibraryService? IpLibrary
    {
        get; init;
    }

    private async void Apply_Click(object sender, RoutedEventArgs e) => await ApplyLinksAsync();

    private async Task ApplyLinksAsync()
    {
        if (saving || !validDraft || !ApplyButton.IsEnabled)
        {
            return;
        }
        if (UnfinishedPort())
        {
            return;
        }
        if (ipEditor?.HasChanges == true)
        {
            // 自动分配的 GPIO 以两份草稿合并后的预览为准，不能从连线页单独提交。
            IpTab.IsSelected = true;
            return;
        }
        saving = true;
        IsEnabled = false;
        try
        {
            Report("正在校验端口和 VE，生成两端接口…");
            await save(Links, null);
        }
        catch (Exception error)
        {
            Report(error.ToString(), true);
        }
        finally
        {
            saving = false;
            IsEnabled = true;
        }
    }
}
