namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Threading;
using StudioX.Application;

public partial class MainWindow
{
    public async Task RenderAg32SynthesisPreviewAsync(string output, string archive)
    {
        void Check(bool ok, string name)
        {
            if (!ok)
            {
                File.WriteAllText(Path.Combine(output, "build.log"), BuildLog.Text);
                throw new InvalidOperationException(name + " · " + Status.Text);
            }
            File.AppendAllText(Path.Combine(output, "checks.txt"), name + Environment.NewLine);
        }
        async Task Layout()
        {
            UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ApplicationIdle);
            UpdateLayout();
        }
        async Task ClickAsync()
        {
            ((IInvokeProvider)new ButtonAutomationPeer(VerilogSynthesisButton).GetPattern(PatternInterface.Invoke)).Invoke();
            await Layout();
            await pendingOperation;
            await Layout();
        }
        var pack = await services.Packs.ImportAsync(archive);
        var ordinary = Path.Combine(output, "ordinary");
        await services.Projects.CreateAsync(pack, "AG32VF303CCT6", "minimal", "ordinary", ordinary);
        await RunAsync(token => OpenProjectAsync(ordinary, token));
        Check(projectDirectory == ordinary && VerilogSynthesisButton.Visibility == Visibility.Collapsed &&
            VerilogSynthesisMenu.Visibility == Visibility.Collapsed, "普通 AG32 工程隐藏综合入口");

        var root = Path.Combine(output, "logic_check");
        await services.Projects.CreateAsync(pack, "AG32VF303CCT6", "minimal", "logic_check", root, enableAg32Logic: true);
        await RunAsync(token => OpenProjectAsync(root, token));
        await OpenSourceAsync("src/main.c", default);
        var main = FindEditor("src/main.c")!;
        const string path = "logic/user_logic.v";
        await OpenSourceAsync(path, default);
        var design = FindEditor(path)!;
        var custom = ThemeService.Dark with
        {
            Id = "studiox.synthesis-preview",
            Colors = new(ThemeService.Dark.Colors)
            {
                ["Accent"] = "#B8E986",
                ["OnAccent"] = "#163020"
            }
        };
        var original = typographySettings;
        foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light, custom })
        {
            Width = theme == custom ? 1000 : 1360;
            ApplyTheme(theme);
            ApplyTypography(theme == custom ? original with
            {
                FontSize = 24
            } : original);
            await Layout();
            var left = VerilogSynthesisButton.TranslatePoint(new Point(), TitleBar).X;
            Check(VerilogSynthesisButton.IsEnabled && VerilogSynthesisButton.IsVisible && VerilogSynthesisMenu.IsEnabled &&
                BuildButton.TranslatePoint(new Point(BuildButton.ActualWidth, 0), TitleBar).X <= left &&
                left + VerilogSynthesisButton.ActualWidth <= DownloadButton.TranslatePoint(new Point(), TitleBar).X &&
                MainToolbar.ActualWidth <= TitleBar.ActualWidth + 1, "编译旁可操作的综合按钮 · " + theme.Id);
            Render(this, Path.Combine(output, theme.Id + ".png"));
        }
        ApplyTheme(ThemeService.Dark);
        ApplyTypography(original);
        Width = 1360;
        const string valid = "module user_logic(input wire sys_clock, output wire result);\nassign result = sys_clock;\nendmodule\n";
        design.Buffer.Text = valid;
        main.Buffer.Insert(0, "#error MCU_MUST_NOT_BUILD\n");
        await ClickAsync();
        Check(buildOutputState == "成功" && !buildOutputTimer.IsEnabled && main.IsDirty && !design.IsDirty &&
            !Directory.Exists(Path.Combine(root, ".build", "ag32-logic", "latest")) &&
            !Directory.EnumerateFiles(root, "*.elf", SearchOption.AllDirectories).Any(), "综合只保存 RTL，不构建固件或位流");
        main.Buffer.Text = main.Source.Text;
        design.Buffer.Text = valid.Replace("= sys_clock;", "= ;");
        await ClickAsync();
        var problem = problemRows.FirstOrDefault(row => row.Origin == VerilogSynthesisOrigin &&
            row.File == path && row.Line == 2 && !row.Diagnostic.IsWarning);
        Check(buildOutputState == "失败" && problem is not null && BuildLog.Text.Contains("ERROR:", StringComparison.OrdinalIgnoreCase),
            "语法错误保留原始诊断与真实行号");
        ShowDocument(main.Tab);
        ShowBottom(4);
        ProblemsGrid.SelectedItem = problem;
        Problem_DoubleClick(ProblemsGrid, new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left));
        await pendingOperation;
        await Layout();
        Check(activeDocument?.RelativePath == path && SourceEditor.TextArea.Caret.Line == 2, "双击综合错误定位 Verilog 源码");
        Render(this, Path.Combine(output, "diagnostic.png"));
        design.Buffer.Text = valid;
        await ClickAsync();
        Check(buildOutputState == "成功" && !problemRows.Any(row => row.Origin == VerilogSynthesisOrigin && !row.Diagnostic.IsWarning),
            "修正源码后再次综合清除旧错误");
    }
}
