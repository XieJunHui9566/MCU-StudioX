namespace StudioX.Desktop;

using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Extensions.Abstractions;

public partial class MainWindow
{
    private async Task VerifyPluginSettingsWindowAsync(string directory, Action<bool, string> check)
    {
        PluginSettingDefinition[] definitions =
        [
            new("trace", "记录调试日志", "boolean", JsonSerializer.SerializeToElement(false), "保留当前会话的运行诊断。"),
            new("label", "采样名称", "string", JsonSerializer.SerializeToElement("电压"), "在图表和导出文件中显示。"),
            new("period", "采样周期（毫秒）", "integer", JsonSerializer.SerializeToElement(20), "设置相邻两次采样之间的间隔。", 1, 100),
            new("group", "设备分组", "string", JsonSerializer.SerializeToElement("主控制板"))
        ];
        var original = definitions.ToDictionary(item => item.Id, item => item.Default);
        var typography = typographySettings;
        var theme = currentTheme;
        var dialog = new PluginSettingsWindow("数据采集 · 设置", definitions, original)
        {
            Owner = this,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000
        };
        async Task Layout()
        {
            dialog.UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ContextIdle);
            dialog.UpdateLayout();
        }
        static bool Fits(FrameworkElement child, FrameworkElement parent)
        {
            var rect = child.TransformToAncestor(parent).TransformBounds(new Rect(child.RenderSize));
            return child.IsVisible && rect.Width > 0 && rect.Height > 0 &&
                   rect.Left >= -1 && rect.Top >= -1 && rect.Bottom <= parent.ActualHeight + 1 && rect.Right <= parent.ActualWidth + 1;
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task Exercise()
        {
            try
            {
                await Layout();
                var host = (DockPanel)dialog.Content;
                var elements = PluginDescendants(host).ToArray();
                T Named<T>(string name) where T : Control =>
                    elements.OfType<T>().Single(element => AutomationProperties.GetName(element) == name);
                var search = Named<TextBox>("搜索设置");
                var period = Named<TextBox>("采样周期（毫秒）");
                var label = Named<TextBox>("采样名称");
                var trace = Named<CheckBox>("记录调试日志");
                var save = elements.OfType<Button>().Single(button => button.IsDefault);
                var cancel = elements.OfType<Button>().Single(button => button.IsCancel);
                var viewport = host.Children.OfType<ScrollViewer>().Single();
                trace.IsChecked = true;
                label.Text = "测试通道";
                Click(Named<Button>("恢复默认 采样名称"));
                check(label.Text == "电压" && trace.IsChecked == true, "单项恢复默认保留其他设置草稿");
                label.Text = "电机电压";
                await Layout();
                Render(host, Path.Combine(directory, "plugin-settings.png"));

                dialog.Width = 400;
                dialog.Height = 280;
                ApplyTheme(ThemeService.Light);
                ApplyTypography(typography with
                {
                    FontSize = 24
                });
                period.Text = "101";
                search.Text = "trace";
                await Layout();
                check(trace.IsVisible && !period.IsVisible && search.FontSize == 24, "插件设置按 ID 搜索并跟随字号");
                Click(save);
                await Layout();
                var error = elements.OfType<TextBlock>().Single(item => item.IsVisible && item.Text.StartsWith("请输入", StringComparison.Ordinal));
                check(dialog.IsVisible && dialog.Values is null && search.Text.Length == 0 && period.SelectionLength == 3 &&
                    Fits(period, viewport) && Fits(error, viewport), "隐藏的越界字段恢复显示，输入和提示均可见");
                check(Fits(save, host) && Fits(cancel, host) && Fits(search, host), "最小设置窗口保留保存、取消和搜索");
                Render(host, Path.Combine(directory, "plugin-settings-error-24.png"));
                period.Text = "100";
                search.Text = "采样名称";
                await Layout();
                check(!error.IsVisible && !period.IsVisible && label.Text == "电机电压", "改正后筛选不丢失设置");
                Click(save);
            }
            finally
            {
                if (dialog.IsVisible)
                {
                    dialog.Close();
                }
            }
        }

        try
        {
            // 预先投递检查，再进入真正的模态窗口。检查异常也先关闭窗口，然后向调用者传播。
            var pending = Dispatcher.InvokeAsync<Task>(Exercise, DispatcherPriority.ContextIdle);
            var saved = dialog.ShowDialog();
            await (await pending);
            check(saved == true && dialog.Values is { } result && result["trace"].GetBoolean() &&
                result["period"].GetInt32() == 100 && result["label"].GetString() == "电机电压" &&
                !original["trace"].GetBoolean(), "插件设置以原始 JSON 类型返回完整副本");
        }
        finally
        {
            ApplyTypography(typography);
            ApplyTheme(theme);
        }
    }
}
