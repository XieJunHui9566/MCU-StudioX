namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Engine;
using static StudioX.Engine.Ag32SoftIpKind;

public partial class Ag32SoftIpView
{
    private static readonly int[] BaudRates = [4800, 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600, 1000000, 2000000, 4000000];

    private int BitTicks(int baud) =>
        (int)Math.Round((snapshot.Clocks.SysMhz ?? 200) * 1000000m / baud, MidpointRounding.AwayFromZero);

    private Ag32SoftIp DefaultUart(string name, int word) => new(name, Uart485, "PAD", BitTicks(115200), "pads")
    {
        Word = word,
        LeadTicks = Initial(Uart485, "LEAD"),
        TailTicks = Initial(Uart485, "TAIL"),
        Mode = Initial(Uart485, "MODE"),
        Inverted = Initial(Uart485, "INVERT") != 0
    };

    private static Ag32SoftIp DefaultSpi(string name, int word) => new(name, Spi, "PAD", Initial(Spi, "BITS"), "pads")
    {
        Word = word,
        LeadTicks = Initial(Spi, "LEAD"),
        TailTicks = Initial(Spi, "TAIL"),
        ActiveTicks = Initial(Spi, "ACTIVE"),
        IdleTicks = Initial(Spi, "IDLE"),
        Mode = Initial(Spi, "MODE"),
        LsbFirst = Initial(Spi, "LSB") != 0,
        Inverted = Initial(Spi, "INVERT") != 0
    };

    private int OneWireMhz => snapshot.Clocks.SysMhz is decimal mhz && mhz is >= 8 and <= 255 && mhz == decimal.Truncate(mhz)
        ? (int)mhz : 0;

    private Ag32SoftIp DefaultOneWire(string name, int word) =>
        new(name, OneWire, "PAD", OneWireMhz, "pads")
        {
            Word = word,
            Mode = Initial(OneWire, "SAMPLE"),
            StrongPullup = Initial(OneWire, "POWER") != 0
        };

    private void OneWireExample_Click(object sender, RoutedEventArgs e) => Change([
        DefaultOneWire("sensor", 0),
        new("event1", Edge, "sensor.done", 1, "status.0"),
        new("regs", Registers, "AHB", 1, "local")
    ], 0);

    private void SerialExample_Click(object sender, RoutedEventArgs e) => Change([
        DefaultUart("line", 0), DefaultSpi("bus", 1),
        new("event1", Edge, "bus.done", 1, "status.0"),
        new("regs", Registers, "AHB", 2, "local")
    ], 1);

    private string? DefaultSignal(Ag32SoftIp? source, Ag32SoftIpKind destination) => source switch
    {
        { Kind: Encoder } when destination == Pwm => source.Name + ".error0",
        { IsSerial: true } when destination == Pwm => source.Name + ".fault",
        { IsSerial: true } when destination == Edge => source.Name + ".done",
        _ => source == null ? null : Compatible(source, 1).FirstOrDefault()
    };

    private IEnumerable<string> Compatible(Ag32SoftIp source, int width)
    {
        if (width is < 1 or > 32)
        {
            yield break;
        }
        if (source.Kind == Registers)
        {
            // 名称编辑中可能暂时含有点号，按逻辑字号生成候选，避免反向解析显示文本。
            for (var word = 0; word < Math.Min(Ag32AhbMap.MaxWords, source.Parameter); word++)
            {
                if (source.Map?[word].Access == Ag32AhbAccess.RO)
                {
                    continue;
                }
                var owner = blocks.FirstOrDefault(p => p.WordIndices.Contains(word));
                for (var first = 0; first + width <= 32; first++)

                {
                    if (owner == null || owner.ExposesWordBit(first + width - 1))

                    {
                        yield return $"{source.Name}.{word}.{first}";
                    }
                }
            }
            yield break;
        }
        foreach (var signal in source.Signals())

        {
            if (source.SignalWidth(signal) == width)
            {
                yield return signal;
            }
        }
    }

    private void SerialTicksChanged(object sender, TextChangedEventArgs e)
    {
        if (updating || sender is not TextBox box || blocks.Length == 0)
        {
            return;
        }
        var ticks = int.TryParse(box.Text, out var n) ? n : 0;
        var p = blocks[active];
        Replace(active, box == Lead ? p with
        {
            LeadTicks = ticks
        } : box == Tail ? p with
        {
            TailTicks = ticks
        } :
            box == ActivePhase ? p with
            {
                ActiveTicks = ticks
            } : p with
            {
                IdleTicks = ticks
            }, true);
    }

    private void BaudChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && Baud.SelectedItem is int baud)

        {
            Replace(active, blocks[active] with
            {
                Parameter = BitTicks(baud)
            });
        }
    }

    private void LevelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && Level.SelectedIndex >= 0)

        {
            Replace(active, blocks[active] with
            {
                Inverted = Level.SelectedIndex == 1
            });
        }
    }

    private void Lsb_Click(object sender, RoutedEventArgs e) =>
        Replace(active, blocks[active] with
        {
            LsbFirst = Lsb.IsChecked == true
        });

    private void StrongPullup_Click(object sender, RoutedEventArgs e) =>
        Replace(active, blocks[active] with
        {
            StrongPullup = StrongPullup.IsChecked == true
        });

    private void ShowSerial(Ag32SoftIp p, bool keepField)
    {
        var serial = p.Kind is Uart485 or Spi;
        WireFields.Visibility = p.Kind == OneWire ? Visibility.Visible : Visibility.Collapsed;
        StrongPullup.IsChecked = p.StrongPullup;
        RouteWidth.Width = new GridLength(serial ? 1.2 : 0, GridUnitType.Star);
        Grid.SetColumn(OutputRoute, serial ? 1 : 0);
        Grid.SetRow(OutputRoute, serial ? 0 : 1);
        OutputRoute.Margin = new Thickness(serial ? 8 : 0, 0, 0, 0);
        LevelLabel.Visibility = Level.Visibility = SerialFields.Visibility = serial ? Visibility.Visible : Visibility.Collapsed;
        if (!serial)
        {
            return;
        }
        var spi = p.Kind == Spi;
        LevelLabel.Text = spi ? "CS 有效电平" : "DE 有效电平";
        Level.ItemsSource = spi ? new[] { "低有效", "高有效" } : new[] { "高有效", "低有效" };
        Level.SelectedIndex = p.Inverted ? 1 : 0;
        LeadLabel.Text = spi ? "CS 前置 · 拍" : "DE 前置 · 拍";
        TailLabel.Text = spi ? "CS 保持 · 拍" : "DE 保持 · 拍";
        ActiveLabel.Text = p.Mode < 2 ? "SCK 高 · 拍" : "SCK 低 · 拍";
        IdleLabel.Text = p.Mode < 2 ? "SCK 低 · 拍" : "SCK 高 · 拍";
        Lsb.Visibility = SpiPhases.Visibility = spi ? Visibility.Visible : Visibility.Collapsed;
        Lsb.IsChecked = p.LsbFirst;
        BaudPanel.Visibility = spi ? Visibility.Collapsed : Visibility.Visible;
        if (!spi)
        {
            Baud.IsEnabled = snapshot.Clocks.SysMhz > 0;
            Baud.ItemsSource = BaudRates.Where(rate => BitTicks(rate) is >= 16 and <= 65535).ToArray();
            Baud.SelectedItem = BaudRates.FirstOrDefault(rate => BitTicks(rate) == p.Parameter);
        }
        if (keepField)
        {
            return;
        }
        Lead.Text = p.LeadTicks.ToString();
        Tail.Text = p.TailTicks.ToString();
        ActivePhase.Text = p.ActiveTicks.ToString();
        IdlePhase.Text = p.IdleTicks.ToString();
    }
}
