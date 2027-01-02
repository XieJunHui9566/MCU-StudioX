namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Application;

public partial class Ag32InterconnectView
{
    private CancellationTokenSource? referenceSearch;
    internal Task ReferencesReady { get; private set; } = Task.CompletedTask;

    private void StartNew_Click(object sender, RoutedEventArgs e)
    {
        ShowNew(AddPanel.Visibility != Visibility.Visible);
        SelectTerminal();
        Body.ScrollToTop();
        if (AddPanel.IsVisible)
        {
            PortName.Focus();
        }
        if (editable)
        {
            Report(notice, !validDraft);
        }
    }

    private void ShowNew(bool open)
    {
        AddPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        StartNew.Content = open ? "返回连线图" : "新建连线";
        NewTitle.Visibility = AddPanel.Visibility;
        ExplainAi.Visibility = ShowPreview.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        if (open && Preview.Visibility == Visibility.Visible)
        {
            SetPreview(false);
        }
        if (open)
        {
            Options.Visibility = Visibility.Collapsed;
        }
        DirectionHint();
    }

    private bool UnfinishedPort()
    {
        if (string.IsNullOrWhiteSpace(PortName.Text))
        {
            return false;
        }
        GpioTab.IsSelected = true;
        ShowNew(true);
        UpdateButtons();
        Report("新端口还未添加到草稿。请先添加，或清空端口名后再应用。", true);
        PortName.Focus();
        return true;
    }

    private void Direction_Changed(object sender, SelectionChangedEventArgs e) => DirectionHint();

    private void Manual_Changed(object sender, RoutedEventArgs e)
    {
        DirectionHint();
        if (PickManually.IsChecked == true)
        {
            Selection.Text = "在左侧选择起始位，也可点「找空位」。";
        }
    }

    private void Width_Changed(object sender, SelectionChangedEventArgs e) => DirectionHint();

    private void PortName_Changed(object sender, TextChangedEventArgs e)
    {
        if (snapshot == null)
        {
            return;
        }
        ShowPortExample();
        DraftChanged?.Invoke();
        if (QuickRoute.IsVisible && validDraft)
        {
            Report(notice);
        }
    }

    private void DirectionHint()
    {
        if (QuickRoute == null || snapshot == null)
        {
            return;
        }
        var creating = AddPanel.Visibility == Visibility.Visible;
        var automatic = creating && PickManually.IsChecked != true;
        Filters.Visibility = Board.Visibility = automatic ? Visibility.Collapsed : Visibility.Visible;
        QuickRoute.Visibility = automatic ? Visibility.Visible : Visibility.Collapsed;
        if (!creating)
        {
            QueueWires();
            return;
        }
        var write = Direction.SelectedIndex == 0;
        var width = WidthPicker.SelectedIndex + 1;
        if (automatic && width > 0)
        {
            var gpio = Ag32PinPlanningService.FindInterconnectSpace(snapshot, Links, Bank.SelectedItem as string, width);
            RouteGpio.Text = gpio == null ? "无连续空位" : width == 1 ? gpio : $"{gpio}–{gpio[^1] - '0' + width - 1}";
            RouteDirection.Text = write ? "写入" : "读取";
            RouteArrow.RenderTransform = new System.Windows.Media.ScaleTransform(write ? 1 : -1, 1);
        }
        NewHint.Text = (automatic ? "自动分配片内 GPIO，不占用封装脚。" : "从下方选中的 GPIO 位开始，按位宽连续分配。") +
            (write ? "FPGA 从输入端口接收数据。" : "请在 user_logic.v 中为输出端口赋值。");
        ShowPortExample();
    }

    private void ShowPortExample()
    {
        if (QuickRoute.Visibility != Visibility.Visible || WidthPicker.SelectedIndex < 0)
        {
            return;
        }
        var write = Direction.SelectedIndex == 0;
        var name = PortName.Text.Trim();
        var empty = name.Length == 0;
        if (empty)
        {
            name = write ? "enable" : "ready";
        }
        var range = WidthPicker.SelectedIndex == 0 ? "" : $"[{WidthPicker.SelectedIndex}:0] ";
        McuExample.Text = write ? $"FPGA_{name}_Write(1);" : $"FPGA_{name}_Read()";
        FpgaExample.Text = (write ? "input" : "output") + $" wire {range}{name}";
        Selection.Text = empty ? $"上图以 {name} 为例。填写端口名即可预览你的接口。" :
            "接口示意 · 添加到草稿后可检查连线，点击「应用并生成」才会写入工程。";
    }

    private void NewOptions_Click(object sender, RoutedEventArgs e)
    {
        var open = AdvancedNew.Visibility != Visibility.Visible;
        if (!open && PickManually.IsChecked == true)
        {
            PickManually.IsChecked = false;
        }
        AdvancedNew.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        NewOptions.Content = open ? "收起选项" : "更多选项";
    }

    private void AutoConnect_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLink == null && Selected?.Port is { Direction: "INPUT" or "OUTPUT" } port)

        {
            Connect(port, automatic: true);
        }
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        Options.Visibility = Options.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        UpdateButtons();
    }

    private void ShowPreview_Click(object sender, RoutedEventArgs e)
    {
        SetPreview(Preview.Visibility != Visibility.Visible);
        if (Preview.IsVisible)
        {
            Preview.BringIntoView();
        }
        else
        {
            Body.ScrollToTop();
        }
    }

    private void SetPreview(bool open)
    {
        Preview.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ShowPreview.Content = open ? "收起预览" : "接口预览";
        UpdatePreview();
    }

    private void Preview_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == Preview && SourceTab != null && snapshot != null)
        {
            UpdatePreview();
        }
    }

    private void CancelSearch()
    {
        referenceSearch?.Cancel();
        referenceSearch = null;
    }

    private void UpdatePreview()
    {
        CancelSearch();
        References.ItemsSource = null;
        OpenMatch.IsEnabled = false;
        if (Preview.Visibility != Visibility.Visible || !SourceTab.IsSelected)
        {
            return;
        }
        var search = referenceSearch = new();
        ReferencesReady = FindReferencesAsync(search);
    }

    private async Task FindReferencesAsync(CancellationTokenSource search)
    {
        var manual = Selected?.Manual;
        var link = SelectedLink;
        var port = Selected?.Port?.Name;
        SourceHint.Text = "正在查找信号引用…";
        try
        {
            // 草稿和选择只在界面线程读取。切换端口时取消旧的逐行匹配。
            var token = search.Token;
            Ag32SignalLocation[] matches = sources == null ? [] :
                await Task.Run(() => sources.Find(manual, link, port, token), token);
            if (search == referenceSearch)
            {
                ShowReferences(matches);
            }
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (search == referenceSearch)
            {
                SourceHint.Text = error.ToString();
            }
        }
        finally
        {
            if (search == referenceSearch)
            {
                referenceSearch = null;
            }
            search.Dispose();
        }
    }
}
