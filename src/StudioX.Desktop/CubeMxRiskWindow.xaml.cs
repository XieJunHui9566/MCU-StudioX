namespace StudioX.Desktop;

using System.Windows;
using StudioX.Application.Editing;

public partial class CubeMxRiskWindow : Window
{
    internal CubeMxRiskWindow(CubeMxSourceRisk risk, string? configurationWarning)
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height - 48;
        MaxWidth = SystemParameters.WorkArea.Width - 48;
        Width = Math.Max(Width, Math.Min(720, FontSize * 26));
        LocationLabel.Text = risk.Location + (risk.Count > 1 ? $" · 第 1 处，共 {risk.Count} 处" : "");
        Advice.Text = risk.Advice;
        if (configurationWarning is not null)
        {
            ConfigurationWarning.Text = configurationWarning;
            ConfigurationWarning.Visibility = Visibility.Visible;
        }
        Loaded += (_, _) => ReturnButton.Focus();
    }

    // 应尽量留出编辑器里已高亮的代码。用屏幕坐标转换避开多显示器缩放差异。
    internal bool Confirm(Window owner, Point firstLine)
    {
        Owner = owner;
        Loaded += (_, _) =>
        {
            var y = PointFromScreen(firstLine).Y;
            const double gap = 46;
            if (y < -gap || y > ActualHeight + gap)
            {
                return;
            }
            var top = PointFromScreen(owner.PointToScreen(new Point())).Y;
            var bottom = PointFromScreen(owner.PointToScreen(new Point(0, owner.ActualHeight))).Y;
            if (y + gap + ActualHeight < bottom)

            {
                Top += y + gap;
            }
            else if (y - gap - ActualHeight > top)

            {
                Top += y - gap - ActualHeight;
            }
        };
        return ShowDialog() == true;
    }

    private void Continue_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
