namespace StudioX.Desktop;

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using StudioX.Engine;
using StudioX.Foundation;

internal sealed class Ag32ConfigurationPreviewView : UserControl
{
    private sealed record Change(string Title, string? Before, string? After)
    {
        public string Label => $"{(Before is null ? "新增" : After is null ? "清除" : "替换")} · {Title}";
    }

    private static readonly JsonSerializerOptions DisplayOptions = new(JsonStore.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Button apply = new() { Content = "应用并生成" };
    private readonly ListBox changes = new() { DisplayMemberPath = nameof(Change.Label), MinWidth = 198, Margin = new(0, 0, 12, 0) };
    private readonly TextBox before = Readout();
    private readonly TextBox after = Readout();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 8) };
    internal CheckBox IncludeVerilog
    {
        get;
    } = new()
    {
        Content = "同时导入源工程的 Verilog 端口绑定",
        ToolTip = "勾选后用源配置替换目标的 Verilog 绑定，目标顶层端口、方向和位范围须匹配。",
        Margin = new(0, 10, 0, 10)
    };
    private Ag32PinPlanValues? preview;
    internal event Action? CancelRequested;
    internal event Action<Ag32PinPlanValues>? ApplyRequested;

    internal Ag32ConfigurationPreviewView(string targetName, Ag32PinPlanSnapshot target, Ag32ConfigurationFile source)
    {
        SetResourceReference(FontFamilyProperty, "WorkbenchFontFamily");
        SetResourceReference(FontSizeProperty, "WorkbenchFontSize");
        SetResourceReference(BackgroundProperty, "Surface");
        SetResourceReference(ForegroundProperty, "Text");
        changes.SetResourceReference(BackgroundProperty, "ToolSurface");
        changes.SetResourceReference(ForegroundProperty, "Text");
        changes.SetResourceReference(BorderBrushProperty, "Border");
        if (TryFindResource("CodeCompletionItemStyle") is Style itemStyle)

        {
            changes.ItemContainerStyle = itemStyle;
        }
        apply.SetResourceReference(StyleProperty, "PrimaryButton");

        var root = new DockPanel { Margin = new(18) };
        var heading = new StackPanel();
        heading.Children.Add(new TextBlock
        {
            Text = $"预览 AG32 配置导入 · {source.ProjectName} → {targetName}   ·   {source.DeviceId} / {source.Package}",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold
        });
        var hasVerilogBindings = source.VerilogBindings.Length > 0;
        var supportsVerilog = target.VerilogSourcePath is not null;
        IncludeVerilog.Visibility = supportsVerilog && hasVerilogBindings ? Visibility.Visible : Visibility.Collapsed;
        heading.Children.Add(IncludeVerilog);
        if (!supportsVerilog)
        {
            var notice = new TextBlock
            {
                Text = hasVerilogBindings ? "仅导入 MCU 配置，Verilog 引脚绑定将跳过。" : "仅导入 MCU 配置。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new(0, 8, 0, 0)
            };
            notice.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            heading.Children.Add(notice);
        }
        heading.Margin = new(0, 0, 0, 8);
        DockPanel.SetDock(heading, Dock.Top);
        root.Children.Add(heading);

        var footer = new StackPanel();
        footer.Children.Add(status);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "返回引脚分配", Margin = new(0, 0, 8, 0) };
        cancel.Click += (_, _) => CancelRequested?.Invoke();
        actions.Children.Add(cancel);
        actions.Children.Add(apply);
        footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var body = new Grid();
        body.ColumnDefinitions.Add(new()
        {
            Width = GridLength.Auto,
            MaxWidth = 260
        });
        body.ColumnDefinitions.Add(new());
        body.ColumnDefinitions.Add(new());
        body.Children.Add(changes);
        var oldPane = Pane("当前工程", before);
        oldPane.Margin = new(0, 0, 8, 0);
        Grid.SetColumn(oldPane, 1);
        body.Children.Add(oldPane);
        var newPane = Pane("导入后", after);
        Grid.SetColumn(newPane, 2);
        body.Children.Add(newPane);
        root.Children.Add(body);
        Content = root;

        changes.SelectionChanged += (_, _) =>
        {
            var item = changes.SelectedItem as Change;
            before.Text = item?.Before ?? "—";
            after.Text = item?.After ?? "—";
        };
        apply.Click += (_, _) =>
        {
            if (preview != null)
            {
                ApplyRequested?.Invoke(preview);
            }
        };
        IncludeVerilog.Checked += (_, _) => Refresh(source, target);
        IncludeVerilog.Unchecked += (_, _) => Refresh(source, target);
        Refresh(source, target);
    }

    private void Refresh(Ag32ConfigurationFile source, Ag32PinPlanSnapshot target)
    {
        try
        {
            preview = source.PlanFor(target, IncludeVerilog.Visibility == Visibility.Visible && IncludeVerilog.IsChecked == true);
            var diff = Compare(Ag32PinPlanValues.FromSnapshot(target), preview);
            changes.ItemsSource = diff;
            changes.SelectedIndex = diff.Count > 0 ? 0 : -1;
            status.Text = diff.Count == 0 ? "配置值一致，可重新生成初始化代码。" :
                $"共 {diff.Count} 项变化。应用后保存引脚配置并重新生成初始化代码。";
            status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            apply.IsEnabled = true;
        }
        catch (StudioXException error)
        {
            preview = null;
            changes.ItemsSource = null;
            status.Text = error.Message;
            status.SetResourceReference(TextBlock.ForegroundProperty, "DiagnosticError");
            apply.IsEnabled = false;
        }
    }

    private static List<Change> Compare(Ag32PinPlanValues current, Ag32PinPlanValues desired)
    {
        var result = new List<Change>();
        void Add<T>(string title, T oldValue, T newValue)
        {
            var oldText = oldValue is null ? null : JsonSerializer.Serialize(oldValue, DisplayOptions);
            var newText = newValue is null ? null : JsonSerializer.Serialize(newValue, DisplayOptions);
            if (!string.Equals(oldText, newText, StringComparison.Ordinal))
            {
                result.Add(new(title, oldText, newText));
            }
        }

        foreach (var number in current.Pins.Concat(desired.Pins).Select(pin => pin.PinNumber).Distinct().Order())
        {
            var oldPin = current.Pins.FirstOrDefault(pin => pin.PinNumber == number);
            var newPin = desired.Pins.FirstOrDefault(pin => pin.PinNumber == number);
            if (oldPin != newPin)

            {
                result.Add(new($"PIN_{number} · {(newPin ?? oldPin)!.Function}", DescribePin(oldPin), DescribePin(newPin)));
            }
        }
        Add("输入时钟 HSE（MHz）", current.Clocks.HseMhz, desired.Clocks.HseMhz);
        Add("系统时钟 SYS（MHz）", current.Clocks.SysMhz, desired.Clocks.SysMhz);
        Add("总线时钟 BUS（MHz）", current.Clocks.BusMhz, desired.Clocks.BusMhz);
        Add("ADC / DAC / 比较器", current.Analog, desired.Analog);
        Add("UART", current.Uarts.Length == 0 ? null : current.Uarts, desired.Uarts.Length == 0 ? null : desired.Uarts);
        Add("SPI / I²C / CAN", current.Buses.Length == 0 ? null : current.Buses, desired.Buses.Length == 0 ? null : desired.Buses);
        Add("定时器 / PWM", current.Timers.Length == 0 ? null : current.Timers, desired.Timers.Length == 0 ? null : desired.Timers);
        Add("RTC / 看门狗", current.System with
        {
            Setup = new()
        }, desired.System with
        {
            Setup = new()
        });
        foreach (var unit in current.System.Setup.Units.Keys.Concat(desired.System.Setup.Units.Keys).Distinct(StringComparer.Ordinal).Order())

        {
            Add(unit, current.System.Setup.Units.GetValueOrDefault(unit)?.OrderBy(pair => pair.Key).ToDictionary(),
                            desired.System.Setup.Units.GetValueOrDefault(unit)?.OrderBy(pair => pair.Key).ToDictionary());
        }
        return result;
    }

    private static string? DescribePin(Ag32PinAssignment? pin)
    {
        if (pin is null)
        {
            return null;
        }
        var description = new List<string>
        {
            $"功能  {Ag32PinFunctionLabels.Display(pin.Function)}",
            $"名称  {pin.Name ?? "—"}",
            "方向  " + (pin.Direction switch { "INPUT" => "输入", "OUTPUT" => "输出", "INOUT" => "双向", _ => "沿用功能定义" })
        };
        if (pin.Function.StartsWith("GPIO", StringComparison.Ordinal))
        {
            description.Add($"电气设置  {Ag32PinSummaryConverter.Describe(pin)}");
            description.Add($"转换速率控制  {(pin.SlewControl ? "开启" : "关闭")}");
            description.Add($"中断  {(pin.Interrupt == "NONE" ? "关闭" : pin.Interrupt + " · 优先级 " + pin.InterruptPriority)}");
        }
        return string.Join("\n", description);
    }

    private static TextBox Readout() => new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private static DockPanel Pane(string title, TextBox box)
    {
        var pane = new DockPanel();
        var label = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 6) };
        DockPanel.SetDock(label, Dock.Top);
        pane.Children.Add(label);
        pane.Children.Add(box);
        return pane;
    }
}
