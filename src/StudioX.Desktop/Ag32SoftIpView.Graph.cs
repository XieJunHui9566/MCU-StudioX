namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using StudioX.Engine;
using static Ag32SoftIpViewLabels;

public partial class Ag32SoftIpView
{
    private const string PinFormat = "StudioX.Ag32SoftIpOutput";
    private const string OutputFormat = "StudioX.Ag32SoftIpSignal";
    private readonly List<(Button[] Inputs, Button[] Outputs)> terminals = [];

    private readonly List<(Button Node, Border? Group)> nodes = [];
    private bool pathsPending;

    // 改变选择只更新两行的样式和属性。不改网表，也不重建所有按钮或重跑生成器。
    private void SelectModule(int index)
    {
        if (active == index || updating || index < 0 || index >= nodes.Count)
        {
            return;
        }
        updating = true;
        try
        {
            void SetArrows(int row, string brush)
            {
                foreach (var arrow in ((Grid)Rows.Children[row]).Children.OfType<System.Windows.Shapes.Path>())

                {
                    arrow.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, brush);
                }
            }
            SetArrows(active, "Muted");
            var previous = nodes[active];
            previous.Node.ClearValue(StyleProperty);
            previous.Group?.SetResourceReference(Border.BorderBrushProperty, "Border");
            active = index;
            SetArrows(index, "Accent");
            nodes[index].Node.SetResourceReference(StyleProperty, "PrimaryButton");
            nodes[index].Group?.SetResourceReference(Border.BorderBrushProperty, "Accent");
            PropertiesScroll.ScrollToTop();
            Inspect(blocks[active], false);
            if (currentPreview != null)
            {
                ShowSelectedEstimate(currentPreview);
            }
            QueuePaths();
        }
        finally
        {
            updating = false;
        }
    }

    private void DrawRows()
    {
        Rows.Children.Clear();
        terminals.Clear();
        nodes.Clear();
        Wires.Children.Clear();
        if (blocks.Length == 0)
        {
            Rows.Children.Add(new TextBlock
            {
                Text = "从上方添加模块，或载入按键、运动控制、串行通信示例。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(10)
            });
            return;
        }
        for (var i = 0; i < blocks.Length; i++)
        {
            var index = i;
            var p = blocks[i];
            var row = new Grid { Margin = new Thickness(0, 9, 0, 9) };
            foreach (var width in new[] { 1d, 0, 1.25d, 0, 1d })

            {
                row.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = width == 0 ? GridLength.Auto : new GridLength(width, GridUnitType.Star),
                    MinWidth = width == 0 ? 30 : 144
                });
            }
            var bank = p.Kind == Ag32SoftIpKind.Registers;
            var pwm = p.Kind == Ag32SoftIpKind.Pwm;
            var encoder = p.Kind == Ag32SoftIpKind.Encoder;
            var wire = p.Kind == Ag32SoftIpKind.OneWire;
            var layout = p.Package?.Layout;
            var size = layout == null ? 1 : Math.Max(1, Math.Max(layout.Inputs.Length, layout.Outputs.Length));
            for (var j = 0; j < size; j++)
            {
                row.RowDefinitions.Add(new()
                {
                    Height = GridLength.Auto
                });
            }
            Border? group = null;
            if (size > 1)
            {
                // 标题与第一个端口对齐，用细线归组其余端口，避免高亮按钮占满画布。
                group = new Border
                {
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Margin = new Thickness(-4),
                    IsHitTestVisible = false
                };
                group.SetResourceReference(Border.BorderBrushProperty, i == active ? "Accent" : "Border");
                Grid.SetColumnSpan(group, 5);
                Grid.SetRowSpan(group, size);
                row.Children.Add(group);
            }
            var inputs = new List<Button>();
            var outputs = new List<Button>();
            if (layout != null)
            {
                for (var j = 0; j < layout.Inputs.Length; j++)
                {
                    var port = layout.Inputs[j];
                    var width = layout.Width(port.Width, p.Settings!);
                    inputs.Add(Terminal(0, $"{port.Name} · {width} 位",
                        new Endpoint(p.Settings!.Sources[j], Width: width).ToString(), false, j, port.Name));
                }
                for (var j = 0; j < layout.Outputs.Length; j++)
                {
                    var port = layout.Outputs[j];
                    var width = layout.Width(port.Width, p.Settings!);
                    outputs.Add(Terminal(4, $"{port.Name} · {width} 位",
                        new Endpoint(p.Settings!.Targets[j], Width: width).ToString(), false, j, port.Name));
                }
            }
            else
            {
                inputs.Add(Terminal(0, wire ? "开漏双向 DQ" : p.IsSerial ? (p.Kind == Ag32SoftIpKind.Spi ? "MISO" : "RX") :
                                pwm ? "故障关断" : encoder ? $"{p.Channels} 路 A/B" : "输入", wire ? p.Pin("dq") : new Endpoint(p.Source).ToString(), false));
            }
            var detail = p.Name;
            if (p.IsSerial && Rate(p, snapshot.Clocks.SysMhz) is { Length: > 0 } rate)
            {
                detail += $" · {rate}";
            }
            if (pwm && p.Parameter > 0 && snapshot.Clocks.SysMhz is decimal mhz && mhz > 0)

            {
                detail += $" · {mhz * 1000 / p.Parameter / (p.Center ? 2 : 1):0.###} kHz";
            }
            if (encoder)
            {
                detail += $" · {p.Parameter} 次滤波";
            }
            if (p.Package?.Access is { } access)
            {
                detail += $" · {access} 字 {p.Word}";
            }
            if (p.Settings is { Words.Length: > 0 } config)
            {
                detail += config.Words.Length > 4 ?
                                $" · {config.Words.Length} 个 AHB 字" : $" · AHB 字 {string.Join(" / ", config.Words)}";
            }
            var node = Terminal(2, p.Package?.Descriptor.Title ?? Label(p.Kind), detail, i == active);
            nodes.Add((node, group));
            if (layout == null)
            {
                outputs.Add(Terminal(4, p.Map is { Interrupt: >= 0 } map ? $"LOCAL_INT{map.Interrupt}" :
                                bank ? "寄存器" : p.StrongPullup ? $"强上拉控制 · RW{p.Word}" : p.IsSerial ? $"收发 · RW{p.Word}" :
                                pwm ? $"PWM · RW{p.Word}" : p.Kind == Ag32SoftIpKind.Edge ? "事件保持" : "输出",
                                bank ? $"{p.Parameter} × 32 位" : p.StrongPullup ? p.Pin("spu") : new Endpoint(p.Target, p.Kind).ToString(), false));
            }
            terminals.Add((inputs.ToArray(), outputs.ToArray()));
            if (!bank && !encoder && !wire)

            {
                for (var j = 0; j < inputs.Count; j++)
                {
                    var input = inputs[j];
                    var pin = j;
                    var width = layout == null ? 1 : layout.Width(layout.Inputs[pin].Width, p.Settings!);
                    string? Connection(DragEventArgs e)
                    {
                        var from = FromNode(e);
                        if (from < 0)
                        {
                            return null;
                        }
                        var producer = blocks[from];
                        if (e.Data.GetData(OutputFormat) is string signal)

                        {
                            return Compatible(producer, width).Contains(signal) ? signal : null;
                        }
                        return width == 1 ? DefaultSignal(producer, p.Kind) : Compatible(producer, width).FirstOrDefault();
                    }
                    input.AllowDrop = true;
                    input.DragOver += (_, e) =>
                    {
                        e.Effects = Connection(e) == null ? DragDropEffects.None : DragDropEffects.Link;
                        e.Handled = true;
                    };
                    input.Drop += (_, e) =>
                    {
                        if (Connection(e) is { } signal && blocks[index] == p)

                        {
                            Replace(index, p.Settings is { } settings ?
                                                            p with
                                                            {
                                                                Settings = settings with
                                                                {
                                                                    Sources = settings.Sources.SetItem(pin, signal)
                                                                }
                                                            } :
                                                            p with
                                                            {
                                                                Source = signal
                                                            });
                        }
                        e.Handled = true;
                    };
                }
            }
            foreach (var handle in outputs.Append(node))
            {
                handle.ToolTip = "拖到另一行的输入端。切换位号或选择单拍脉冲请使用右侧输入来源。";
                handle.PreviewMouseLeftButtonDown += (_, e) => origin = e.GetPosition(handle);
                handle.PreviewMouseLeftButtonUp += (_, _) => origin = null;
                handle.PreviewMouseMove += (_, e) =>
                {
                    if (origin is not Point start || e.LeftButton != MouseButtonState.Pressed ||
                        (e.GetPosition(handle) - start).Length < SystemParameters.MinimumHorizontalDragDistance)
                    {
                        return;
                    }
                    origin = null;
                    handle.ReleaseMouseCapture();
                    var data = new DataObject(PinFormat, index);
                    if (layout != null && handle != node)

                    {
                        data.SetData(OutputFormat, p.Name + "." + layout.Outputs[outputs.IndexOf(handle)].Name);
                    }
                    DragDrop.DoDragDrop(handle, data, DragDropEffects.Link);
                };
            }
            foreach (var column in new[] { 1, 3 })
            {
                if (column == 1 && inputs.Count == 0 || column == 3 && outputs.Count == 0)
                {
                    continue;
                }
                var arrow = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M0,5 L24,5 M18,0 L24,5 L18,10"),
                    StrokeThickness = 1.6,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                arrow.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, i == active ? "Accent" : "Muted");
                Grid.SetColumn(arrow, column);
                row.Children.Add(arrow);
            }
            Rows.Children.Add(row);

            int FromNode(DragEventArgs e) => e.Data.GetData(PinFormat) is int n && n >= 0 && n < blocks.Length && n != index ? n : -1;

            Button Terminal(int column, string caption, string detail, bool selected, int pin = 0, string? port = null)
            {
                var content = new StackPanel { Margin = new Thickness(1, 3, 1, 3) };
                var title = new TextBlock { Text = caption, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
                if (!selected)
                {
                    title.SetResourceReference(ForegroundProperty, "Muted");
                }
                content.Children.Add(title);
                content.Children.Add(new TextBlock
                {
                    Text = detail,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 3, 0, 0)
                });
                var button = new Button { Content = content };
                if (selected)
                {
                    button.SetResourceReference(StyleProperty, "PrimaryButton");
                }
                button.Click += (_, _) =>
                {
                    SelectModule(index);
                    if (column == 2 || bank || wire || column == 4 && encoder)
                    {
                        return;
                    }
                    if (port != null)
                    {
                        PickPort(column == 0, port);
                        return;
                    }
                    var picker = column == 0 ? InputPicker : OutputPicker;
                    picker.Focus();
                    picker.IsDropDownOpen = true;
                };
                if (port != null)
                {
                    Grid.SetRow(button, pin);
                    button.Margin = new Thickness(0, 2, 0, 2);
                }
                Grid.SetColumn(button, column);
                row.Children.Add(button);
                return button;
            }
        }
        QueuePaths();
    }

    private void QueuePaths()
    {
        if (pathsPending)
        {
            return;
        }
        pathsPending = true;
        Dispatcher.InvokeAsync(() =>
        {
            pathsPending = false;
            if (IsVisible)
            {
                DrawPaths();
            }
        }, DispatcherPriority.Loaded);
    }

    private void GraphSizeChanged(object sender, SizeChangedEventArgs e) => QueuePaths();

    private void DrawPaths()
    {
        Wires.Children.Clear();
        if (terminals.Count != blocks.Length)
        {
            return;
        }
        var byName = new Dictionary<string, (int Row, Button Pin)>();
        for (var i = 0; i < blocks.Length; i++)
        {
            var outputs = terminals[i].Outputs;
            if (blocks[i].Package?.Layout is { } layout)
            {
                for (var j = 0; j < layout.Outputs.Length; j++)

                {
                    byName[blocks[i].Name + "." + layout.Outputs[j].Name] = (i, outputs[j]);
                }
            }
            else
            {
                foreach (var signal in blocks[i].Signals())
                {
                    byName[signal] = (i, outputs[0]);
                }
            }
        }
        for (var i = 0; i < blocks.Length; i++)

        {
            for (var j = 0; j < terminals[i].Inputs.Length; j++)
            {
                var src = blocks[i].Settings?.Sources[j] ?? blocks[i].Source;
                if (!byName.TryGetValue(src.Split('[')[0], out var from) || from.Row == i)
                {
                    continue;
                }
                var source = from.Row;
                var start = from.Pin;
                var end = terminals[i].Inputs[j];
                var sign = Math.Sign(i - source);
                var a = start.TranslatePoint(new Point(start.ActualWidth, start.ActualHeight / 2), Wires);
                var b = end.TranslatePoint(new Point(0, end.ActualHeight / 2), Wires);
                var row = (Grid)Rows.Children[source];
                var via = row.TranslatePoint(new Point(0, sign > 0 ? row.ActualHeight + 9 : -9), Wires).Y;
                var right = a.X + 7;
                var left = b.X - 7;
                var points = new PointCollection { a, new(right, a.Y), new(right, via), new(left, via),
                new(left, b.Y), b, new(b.X - 4, b.Y - 3), b, new(b.X - 4, b.Y + 3) };
                var line = new System.Windows.Shapes.Polyline { Points = points, StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round };
                line.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, active == i || active == source ? "Accent" : "Muted");
                Wires.Children.Add(line);
            }
        }
    }
}
