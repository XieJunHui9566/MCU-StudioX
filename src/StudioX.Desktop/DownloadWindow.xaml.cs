namespace StudioX.Desktop;

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using StudioX.Engine;
using StudioX.Packages;

public partial class DownloadWindow : Window
{
    private const string PendingSelection = "绑定芯片请点击“保存设置并读取绑定”。仅保存探针设置请先点击“清空选择”。";
    private readonly DownloadConfiguration configuration;
    internal string? BoardMarking
    {
        get; private set;
    }
    public DownloadOptions? Options
    {
        get; private set;
    }
    public DownloadWindow(DownloadConfiguration configuration)
    {
        this.configuration = configuration;
        InitializeComponent();
        MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height - 64);
        if (configuration.RequiresBoardBinding)
        {
            ShowBoardBinding(configuration.BoundBoard);
        }
        TargetLabel.Text = configuration.Device.DisplayName;
        ProbePicker.ItemsSource = configuration.OpenOcd.Probes;
        ProbePicker.SelectedValue = configuration.Options.ProbeId;
        SpeedInput.Text = configuration.Options.SpeedKhz.ToString(CultureInfo.InvariantCulture);
        SerialInput.Text = configuration.Options.Serial ?? "";
        LegacyStLink.IsChecked = Stm32SwdPolicy.SupportsHla(configuration) && configuration.Options.UseStLinkHla;
    }
    private void Probe_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (SpeedInput is not null && ProbePicker.SelectedItem is DebugProbeDefinition probe)
        {
            var selected = configuration with
            {
                Options = new(probe.Id, probe.DefaultSpeedKhz)
            };
            LegacyStLink.IsChecked = false;
            LegacyStLink.Visibility = Stm32SwdPolicy.SupportsHla(selected) ? Visibility.Visible : Visibility.Collapsed;
            SpeedInput.Text = probe.DefaultSpeedKhz.ToString(CultureInfo.InvariantCulture);
            UpdateSpeedHint();
            SerialInput?.Clear();
            if (SerialInput is not null)
            {
                SerialInput.IsEnabled = probe.Transport != "sdi";
            }
            if (SpeedLabel is not null)
            {
                SpeedLabel.Text = probe.Transport == "sdi" ? "SDI 速度（400 / 4000 / 6000 kHz，单台 WCH-Link）" : "调试接口速度（kHz）";
            }
        }
    }
    private void Speed_Changed(object sender, TextChangedEventArgs e) => UpdateSpeedHint();

    private void UpdateSpeedHint()
    {
        if (SpeedHint is null)
        {
            return;
        }
        SpeedHint.Visibility = Visibility.Collapsed;
        if (ProbePicker.SelectedItem is not DebugProbeDefinition probe ||
            !int.TryParse(SpeedInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var speed) ||
            speed is < 100 or > 15000)
        {
            return;
        }
        var selected = configuration with
        {
            Options = new(probe.Id, speed)
        };
        var effective = Stm32SwdPolicy.SpeedKhz(selected);
        if (effective >= speed)
        {
            return;
        }
        SpeedHint.Text = $"保留设定值。此目标下载和调试按 {effective} kHz 连接。";
        SpeedHint.Visibility = Visibility.Visible;
    }
    private void ShowBoardBinding(string? bound)
    {
        BoardPanel.Visibility = Visibility.Visible;
        BindingLabel.Text = bound is null ? "芯片未绑定" :
            configuration.BoundBoardModel is { } model ? $"已绑定 · {model} · {bound}" : $"已绑定芯片 · {bound}";
        BoardModel.ItemsSource = configuration.BoardModels;
        // 工程声明或上一次的绑定不能替代用户对本次实物的确认，只有一个候选也不代选。
        BoardModel.SelectedIndex = -1;
        BoardModel.IsEnabled = BoardModel.Items.Count > 0;
        BoardPlaceholder.Text = BoardModel.IsEnabled ? "请按实物丝印或标签选择" : "当前目标没有可绑定的料号";
        BoardHint.Text = (BoardModel.Items.Count > 0 ? "同容量芯片可能共用 ID，请核对封装和版本后缀。" : "请核对工程型号和器件包。") +
            "绑定仅通过 SWD 读取身份，不擦写固件。换板后请重新绑定。";
    }

    private void BoardModel_Changed(object sender, SelectionChangedEventArgs e)
    {
        var selected = BoardModel.SelectedItem is string;
        BoardPlaceholder.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        ClearBoard.IsEnabled = BindBoard.IsEnabled = selected;
        if (ErrorLabel.Text == PendingSelection)
        {
            ErrorLabel.Text = "";
        }
    }

    private void ClearBoard_Click(object sender, RoutedEventArgs e)
    {
        BoardModel.SelectedIndex = -1;
        BoardModel.Focus();
    }

    private void BindBoard_Click(object sender, RoutedEventArgs e)
    {
        if (!configuration.RequiresBoardBinding || BoardModel.SelectedItem is not string marking ||
            !configuration.BoardModels.Contains(marking, StringComparer.Ordinal))
        {
            BoardModel.Focus();
            ShowError("请先核对并选择实物完整料号。");
            return;
        }
        Accept(marking);
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        if (configuration.RequiresBoardBinding && BoardModel.SelectedItem is not null)
        {
            ShowError(PendingSelection);
            return;
        }
        Accept(null);
    }

    private void Accept(string? marking)
    {
        if (ProbePicker.SelectedItem is not DebugProbeDefinition probe || !int.TryParse(SpeedInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var speed) || speed is < 100 or > 15000)
        {
            ShowError("请选择烧录器，并输入 100–15000 kHz 的速度。");
            return;
        }
        if (SerialInput.Text.Length > 100 || SerialInput.Text.Any(char.IsControl))
        {
            ShowError("序列号格式无效。");
            return;
        }
        if (probe.Transport == "sdi" && speed is not (400 or 4000 or 6000))
        {
            ShowError("WCH-Link 速度请选择 400、4000 或 6000 kHz。");
            return;
        }
        Options = new(probe.Id, speed, SerialInput.Text.Trim())
        {
            UseStLinkHla = LegacyStLink.Visibility == Visibility.Visible && LegacyStLink.IsChecked == true
        };
        BoardMarking = marking;
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        // 保存按钮固定在表单之外。校验失败时需滚到表单末尾的诊断。
        ErrorLabel.Text = message;
        Dispatcher.InvokeAsync(() => ErrorLabel.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
