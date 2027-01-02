namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StudioX.Application.Mcp;
using StudioX.Application.Plugins;

/// <summary>展示插件目录、显式启停和一次性审批；插件运行与文件事务交给应用服务。</summary>
public partial class PluginManagerView : UserControl
{
    private PluginManagerService? service;
    private PluginCatalogEntry[] entries = [];
    private CancellationTokenSource? operation;
    private Task pendingOperation = Task.CompletedTask;
    private bool stopped;
    public Func<string, Task>? ShowSettingsRequestedAsync
    {
        get; set;
    }
    public Func<string, Task>? ShowDebugRequestedAsync
    {
        get; set;
    }
    public Func<CancellationToken, Task>? WorkspaceChangedAsync
    {
        get; set;
    }
    public Action? CancelCommandRequested
    {
        get; set;
    }
    public bool IsOperating => operation is not null;

    private PluginCatalogView catalog = null!;
    private PluginDetailView details = null!;
    private PluginCatalogRow[] rows = [];
    private readonly Dictionary<string, PluginActiveContribution> runningPlugins = new(StringComparer.Ordinal);
    internal Action<PluginCatalogRow>? ShowDetails
    {
        get; set;
    }
    internal Action<string>? OpenActivity
    {
        get; set;
    }
    internal Action<bool>? ShowTools
    {
        get; set;
    }

    public PluginManagerView() => InitializeComponent();

    internal void Attach(PluginManagerService manager, PluginCatalogView sidebar, PluginDetailView detail)
    {
        service = manager;
        catalog = sidebar;
        details = detail;
        catalog.ImportButton.Click += Import_Click;
        catalog.RefreshButton.Click += Refresh_Click;
        catalog.CancelButton.Click += Cancel_Click;
        details.CancelOperation.Click += Cancel_Click;
        details.StopCommand.Click += CancelCommand_Click;
        catalog.Requested = details.Requested = Request;
        catalog.OperationStatus.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Text") { Source = OperationStatus });
        details.Operation.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Text") { Source = OperationStatus });
        ShowCatalog();
    }

    public async Task RefreshAsync(CancellationToken token = default)
    {
        if (service is null || stopped)
        {
            return;
        }
        SetCatalog(await service.ListAsync(token));
    }

    internal void SetCatalog(IReadOnlyList<PluginCatalogEntry> items)
    {
        entries = items.ToArray();
        ShowCatalog();
    }

    private void ShowCatalog()
    {
        var busy = operation is not null || stopped;
        rows = entries.Select(entry =>
        {
            runningPlugins.TryGetValue(entry.Id, out var active);
            bool current = active is not null && entry.Enabled && entry.Manifest?.Version == active.Manifest.Version;
            return new PluginCatalogRow(entry, busy, current && active!.Contribution.Settings.Length > 0,
                current && active!.Contribution.DebugAdapters.Length > 0, current, current && active!.Contribution.Panels.Length > 0);
        }).ToArray();
        catalog.Present(rows, busy);
        details.CancelOperation.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (details.PluginId is { } id)

        {
            PresentDetail(rows.FirstOrDefault(row => row.Entry.Id == id));
        }
    }

    private void PresentDetail(PluginCatalogRow? row)
    {
        details.Present(row, row is null ? null : runningPlugins.GetValueOrDefault(row.Entry.Id),
            CommandsHost.Children.OfType<Button>());
    }

    public void SetContributions(IReadOnlyList<PluginActiveContribution> contributions, Func<string, bool> running)
    {
        runningPlugins.Clear();
        foreach (var plugin in contributions.Where(p => running(p.Id)))
        {
            runningPlugins[plugin.Id] = plugin;
        }
        ShowCatalog();
    }

    private async void Request(PluginCatalogRow row, PluginAction action)
    {
        // 打开的菜单可能跨越刷新、卸载或工程切换，迟到的操作不能作用到新会话。
        if (!rows.Contains(row) || stopped)
        {
            return;
        }
        var id = row.Entry.Id;
        try
        {
            switch (action)
            {
                case PluginAction.Details:
                    PresentDetail(row);
                    ShowDetails?.Invoke(row);
                    break;
                case PluginAction.Open when row.CanOpen:
                    OpenActivity?.Invoke(id);
                    break;
                case PluginAction.Tools:
                case PluginAction.Log:
                    ShowTools?.Invoke(action == PluginAction.Log);
                    break;
                case PluginAction.CopyId:
                    Clipboard.SetText(id);
                    OperationStatus.Text = "已复制 " + id;
                    break;
                case PluginAction.Settings when row.CanSettings && ShowSettingsRequestedAsync is not null:
                    await ShowSettingsRequestedAsync(id);
                    break;
                case PluginAction.Debug when row.CanDebug && ShowDebugRequestedAsync is not null:
                    await ShowDebugRequestedAsync(id);
                    break;
                case PluginAction.Toggle when row.CanToggle:
                    if (!row.Entry.Enabled && MessageBox.Show(Window.GetWindow(catalog) ?? Window.GetWindow(details),
                        $"允许“{row.DisplayName}”以当前用户权限运行？\n\n{id}  ·  {row.VersionText}\n{row.CapabilityText}\n\n请仅启用你信任的插件。",
                        "启用插件", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    {
                        return;
                    }
                    if (!rows.Contains(row))
                    {
                        return;
                    }
                    await RunAsync(async token =>
                    {
                        await service!.SetEnabledAsync(id, !row.Entry.Enabled, token);
                        if (WorkspaceChangedAsync is not null)
                        {
                            await WorkspaceChangedAsync(token);
                        }
                        OperationStatus.Text = row.DisplayName + (row.Entry.Enabled ? " 已停用。" : " 已启用。");
                    });
                    break;
                case PluginAction.Uninstall when row.CanUninstall:
                    if (MessageBox.Show(Window.GetWindow(catalog) ?? Window.GetWindow(details),
                        $"卸载“{row.DisplayName}”？\n\n{id}  ·  {row.VersionText}", "卸载插件",
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes || !rows.Contains(row))
                    {
                        return;
                    }
                    await RunAsync(async token =>
                    {
                        await service!.UninstallAsync(id, token);
                        if (WorkspaceChangedAsync is not null)
                        {
                            await WorkspaceChangedAsync(token);
                        }
                        OperationStatus.Text = row.DisplayName + " 已卸载。";
                    });
                    break;
            }
        }
        catch (Exception error)
        {
            Log(error.ToString());
            OperationStatus.Text = "插件操作失败：" + error.Message;
        }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "安装工作台插件", Filter = "StudioX 插件|*.studioxplugin", CheckFileExists = true };
        if (picker.ShowDialog(Window.GetWindow(catalog)) != true)
        {
            return;
        }
        PluginCatalogEntry? installed = null;
        await RunAsync(async token =>
        {
            installed = await service!.ImportAsync(picker.FileName, token);
            OperationStatus.Text = installed.DisplayName + " 已安装，启用后才会运行。";
        });
        if (installed is not null && rows.FirstOrDefault(row => row.Entry.Id == installed.Id) is { } row)
        {
            catalog.CatalogFilter.Clear();
            catalog.CatalogList.SelectedItem = row;
            catalog.CatalogList.ScrollIntoView(row);
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync(token =>
        {
            OperationStatus.Text = "已刷新本机插件。";
            return Task.CompletedTask;
        });
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => operation?.Cancel();

    private void CancelCommand_Click(object sender, RoutedEventArgs e) => CancelCommandRequested?.Invoke();

    private void CommandFilter_TextChanged(object sender, TextChangedEventArgs e) => FilterCommands();

    public void FilterCommands()
    {
        if (CommandsHost is null || CommandFilter is null)
        {
            return;
        }
        var query = CommandFilter.Text.Trim();
        var any = false;
        foreach (var button in CommandsHost.Children.OfType<Button>())
        {
            var matches = (Convert.ToString(button.Content) ?? "").Contains(query, StringComparison.OrdinalIgnoreCase);
            button.Visibility = matches ? Visibility.Visible : Visibility.Collapsed;
            any |= matches;
        }
        EmptyCommandsHint.Visibility = query.Length > 0 && !any ? Visibility.Visible : Visibility.Collapsed;
    }

    public void FocusCommandFilter()
    {
        CommandFilter.BringIntoView();
        CommandFilter.Focus();
        CommandFilter.SelectAll();
    }

    public void SetCommandRunning(bool running)
    {
        CommandStatus.Text = running ? "插件命令正在执行…" : "";
        CancelCommandButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        details.StopCommand.Visibility = CancelCommandButton.Visibility;
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (operation is not null || service is null || stopped)
        {
            return;
        }
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        ShowCatalog();
        OperationStatus.Text = "正在处理插件…";
        try
        {
            pendingOperation = action(cancellation.Token);
            await pendingOperation;
            await RefreshAsync(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            OperationStatus.Text = "插件操作已取消。";
        }
        catch (Exception error)
        {
            Log(error.ToString());
            OperationStatus.Text = "插件操作失败：" + error.Message;
        }
        finally
        {
            operation = null;
            ShowCatalog();
        }
    }

    public void Log(string message)
    {
        DiagnosticLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}\n");
        if (DiagnosticLog.Text.Length > 100_000)
        {
            DiagnosticLog.Text = "[较早日志已截断]\n" + DiagnosticLog.Text[^80_000..];
        }
        DiagnosticLog.ScrollToEnd();
    }

    public async Task<bool> RequestApprovalAsync(StudioXMcpApprovalRequest request,
        Func<bool> isCurrent, CancellationToken token)
    {
        if (!isCurrent() || token.IsCancellationRequested)
        {
            return false;
        }
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = "插件请求执行操作", FontWeight = FontWeights.SemiBold });
        body.Children.Add(new TextBlock
        {
            Text = $"工程：{Bound(request.Project, 350)}\n工具：{Bound(request.Tool, 100)}\n{Bound(request.Summary, 1600)}",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 10)
        });
        var card = new Border { Child = body, BorderThickness = new Thickness(1), Padding = new Thickness(12), CornerRadius = new CornerRadius(6) };
        card.SetResourceReference(Border.BorderBrushProperty, "Accent");
        card.SetResourceReference(Border.BackgroundProperty, "ChromeSurface");
        var choice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var buttons = new WrapPanel();
        var reject = new Button { Content = "拒绝本次", Padding = new Thickness(12, 5, 12, 5) };
        var approve = new Button
        {
            Content = "允许本次",
            IsEnabled = request.Summary.Length <= 1600 && request.Project.Length <= 350 && request.Tool.Length <= 100,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(8, 0, 0, 0)
        };
        reject.Click += (_, _) => choice.TrySetResult(false);
        approve.Click += (_, _) => choice.TrySetResult(isCurrent() && !token.IsCancellationRequested);
        buttons.Children.Add(reject);
        buttons.Children.Add(approve);
        body.Children.Add(buttons);
        ApprovalHost.Children.Add(card);
        card.BringIntoView();
        reject.Focus();
        using var cancelled = token.Register(() => choice.TrySetResult(false));
        try
        {
            return await choice.Task && isCurrent() && !token.IsCancellationRequested;
        }
        finally
        {
            // 审批只存在于等待选择期间，不把已批准卡片留在界面。
            ApprovalHost.Children.Remove(card);
        }
    }

    private static string Bound(string value, int maximum) => value.Length <= maximum ? value : value[..maximum] + "…[信息过长，只能拒绝]";

    public async Task ShutdownAsync()
    {
        stopped = true;
        operation?.Cancel();
        try
        {
            await pendingOperation;
        }
        catch (Exception error)
        {
            // 操作回调已展示诊断，继续释放窗口拥有的取消源和贡献。
            Log(error.ToString());
        }
        CommandsHost.Children.Clear();
        PanelsHost.Children.Clear();
    }
}
