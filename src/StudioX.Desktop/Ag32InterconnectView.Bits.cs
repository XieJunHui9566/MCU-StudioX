namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Engine;

public partial class Ag32InterconnectView
{
    private int exampleValue;

    private void ResetExample_Click(object sender, RoutedEventArgs e) => ResetBits();

    private void ResetBits()
    {
        BitValues.Children.Clear();
        Example.Text = "";
        ResetExample.Visibility = SelectedLink is null ? Visibility.Collapsed : Visibility.Visible;
        if (SelectedLink is not { } link)
        {
            BitHint.Text = Selected?.Manual is not null ? "手写连线的方向取决于使能和业务逻辑，请查看信号路径。" :
                "选中一条连线即可逐位查看 GPIO 和 Verilog 的对应关系。";
            return;
        }
        exampleValue = link.ToLogic ? link.Initial : 0;
        BitHint.Text = $"离线示意 · 点击切换{(link.ToLogic ? " MCU 写入值" : " FPGA 输出值")}，不改启动值，不访问硬件";
        for (var i = link.Width - 1; i >= 0; i--)
        {
            var bit = i;
            var button = new Button
            {
                Margin = new Thickness(0, 0, 6, 4),
                Padding = new Thickness(10, 4, 10, 4),
                ToolTip = $"{link.Bit(i)} {(link.ToLogic ? "→" : "←")} {link.Signal(i)} · 数据位 {i}"
            };
            button.Click += (_, _) =>
            {
                exampleValue ^= 1 << bit;
                ShowExample(link);
            };
            BitValues.Children.Add(button);
        }
        ShowExample(link);
    }

    private void ShowExample(Ag32InterconnectLink link)
    {
        for (var i = 0; i < link.Width; i++)
        {
            var button = (Button)BitValues.Children[link.Width - 1 - i];
            var value = (exampleValue >> i) & 1;
            button.Content = $"{link.Bit(i)}  ·  {value}\n{link.Signal(i)}";
            button.SetResourceReference(StyleProperty, value == 0 ? (object)typeof(Button) : "PrimaryButton");
        }
        var literal = $"{link.Width}'b{Convert.ToString(exampleValue, 2).PadLeft(link.Width, '0')}";
        var masked = $"{link.Bank} & 0x{link.Mask:X2} = 0x{exampleValue << link.Offset:X2}";
        var delay = link.RegisterWrite ? "经 SYSCLK 上升沿 → " : "";
        Example.Text = link.ToLogic
            ? $"{link.Function}({exampleValue});   →   {masked}   →   {delay}{PortLabel(link.Port)} = {literal}"
            : $"{PortLabel(link.Port)} = {literal}   →   {masked}   →   {link.Function}() 返回 {exampleValue}";
    }
}
