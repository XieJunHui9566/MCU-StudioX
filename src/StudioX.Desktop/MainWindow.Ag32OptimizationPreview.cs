namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Engine.Hdl;

public partial class MainWindow
{
    // 只操作新建的隔离工程。保存使用工作台按钮，回读走与重新打开配置页相同的服务。
    internal async Task RenderAg32OptimizationPreviewAsync(string output, string archive)
    {
        void Check(bool ok, string message)
        {
            if (!ok)
            {
                Render(this, Path.Combine(output, "failure.png"));
                throw new InvalidOperationException(message + " · " + Status.Text);
            }
            File.AppendAllText(Path.Combine(output, "checks.txt"), message + Environment.NewLine);
        }

        async Task LayoutAsync()
        {
            UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ApplicationIdle);
            UpdateLayout();
        }

        async Task ReachAsync(FrameworkElement control, string name)
        {
            control.BringIntoView();
            await LayoutAsync();
            // 检查工作台最终命中的元素，滚动后按钮不能仍被父容器裁切或被其它面板盖住。
            bool Hits(double x, double y)
            {
                var point = control.TranslatePoint(new Point(x, y), this);
                return InputHitTest(point) is Visual hit && (hit == control || control.IsAncestorOf(hit));
            }
            var w = control.ActualWidth;
            var h = control.ActualHeight;
            Check(control.IsEnabled && control.IsVisible && w > 16 && h > 16 &&
                Hits(6, 6) && Hits(w / 2, h / 2) && Hits(w - 6, h - 6), name + " 可滚动到达且可操作");
        }

        var root = Path.Combine(output, "timing_modes");
        var pack = await services.Packs.ImportAsync(archive);
        await services.Projects.CreateAsync(pack, "AG32VF303CCT6", "minimal", "timing_modes", root, enableAg32Logic: true);
        await RunAsync(token => OpenProjectAsync(root, token));
        await ShowHdlWorkflowPageAsync();
        await LayoutAsync();
        var choice = HdlWorkflow.TimingOptimization;
        var save = HdlWorkflow.SaveBuildButton;
        var original = HdlWorkflow.ReadBuild();
        var simulation = await services.HdlWorkflow.ReadSimulationAsync(root);
        Check(projectDirectory == root && HdlWorkflowTab.IsSelected && choice.Items.Count == 3 &&
            choice.SelectedIndex == 1 && original.TimingOptimization == Ag32TimingOptimization.Balanced &&
            !HdlWorkflow.BuildDirty, "新建工程默认均衡，加载配置未产生修改");

        var accent = ThemeService.Dark with
        {
            Id = "studiox.optimization-preview",
            Colors = new(ThemeService.Dark.Colors)
            {
                ["Accent"] = "#B8E986",
                ["OnAccent"] = "#163020"
            }
        };
        var normal = typographySettings;
        var hints = new HashSet<string>(StringComparer.Ordinal);
        WindowState = WindowState.Normal;
        try
        {
            foreach (var (mode, index, theme, screen) in new[]
            {
                (Ag32TimingOptimization.Fast, 0, ThemeService.Dark, "fast-dark"),
                (Ag32TimingOptimization.Balanced, 1, ThemeService.Light, "balanced-light"),
                (Ag32TimingOptimization.HighPerformance, 2, accent, "performance-narrow")
            })
            {
                var narrow = theme == accent;
                ApplyTheme(theme);
                ApplyTypography(narrow ? normal with
                {
                    FontSize = 24
                } : normal);
                Width = narrow ? 1000 : 1360;
                Height = narrow ? 650 : 900;
                await LayoutAsync();
                Check(!HdlWorkflow.BuildDirty && (!narrow || choice.FontSize == 24), screen + " 切换主题及字号保留配置");
                await ReachAsync(choice, screen + " 优化模式");
                choice.SelectedIndex = index;
                await LayoutAsync();
                var hint = HdlWorkflow.TimingOptimizationHint;
                Check(HdlWorkflow.BuildDirty && HdlWorkflow.ReadBuild().TimingOptimization == mode &&
                    hint.IsVisible && !string.IsNullOrWhiteSpace(hint.Text) && hints.Add(hint.Text),
                    screen + " 选择模式后提示更新，草稿标记为已修改");
                Render(this, Path.Combine(output, screen + ".png"));
                await ReachAsync(save, screen + " 保存构建配置");
                if (narrow)
                {
                    Render(this, Path.Combine(output, "save-narrow.png"));
                }
                ((IInvokeProvider)new ButtonAutomationPeer(save).GetPattern(PatternInterface.Invoke)).Invoke();
                await LayoutAsync();
                await pendingOperation;
                await LayoutAsync();
                var stored = await services.HdlWorkflow.ReadBuildAsync(root);
                Check(!HdlWorkflow.BuildDirty && stored.TimingOptimization == mode &&
                    stored.Sources.SequenceEqual(original.Sources) && stored.Defines.SequenceEqual(original.Defines) &&
                    stored.IncludeDirectories.SequenceEqual(original.IncludeDirectories) && stored.SdcFiles.SequenceEqual(original.SdcFiles),
                    screen + " 保存后回读一致，其它设计输入未改变");
                // 先切到不同项再加载，确保检查的是持久化值而非下拉框残留状态。
                choice.SelectedIndex = (index + 1) % 3;
                HdlWorkflow.Load(stored, simulation);
                await LayoutAsync();
                Check(!HdlWorkflow.BuildDirty && choice.SelectedIndex == index && HdlWorkflow.ReadBuild().TimingOptimization == mode,
                    screen + " 重新加载恢复所选模式，不产生草稿");
            }
        }
        finally
        {
            if (HdlWorkflow.BuildDirty)
            {
                HdlWorkflow.Load(original, simulation);
            }
        }
    }
}
