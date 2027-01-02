namespace StudioX.Desktop;

using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using StudioX.Application.Plugins;
using StudioX.Engine;
using StudioX.Extensions.Abstractions;

public partial class MainWindow
{
    private PluginWorkspaceSession? pluginWorkspace;
    private PluginWorkspaceSession? pluginApplication;
    private CancellationTokenSource? pluginApplicationCancellation;
    private PluginWorkspaceSession? pluginInvocationSession;
    private PluginWorkspaceBroker? pluginBroker;
    private CancellationTokenSource? pluginWorkspaceCancellation;
    private CancellationTokenSource? pluginInvocationCancellation;
    private Task pluginInvocationTask = Task.CompletedTask;
    private int pluginGeneration;
    private int pluginCatalogDirty;
    private bool pluginCatalogRefreshing;
    private readonly List<KeyBinding> pluginBindings = [];
    private readonly List<MenuItem> pluginContextItems = [];
    private readonly List<PluginUiCommand> pluginCommands = [];
    private readonly HashSet<string> pluginStopped = new(StringComparer.Ordinal);
    private readonly Dictionary<KeyBinding, string> pluginBindingOwners = [];
    private readonly Dictionary<(string Plugin, string Command), string> pluginShortcuts = [];
    private readonly Dictionary<string, (PluginPanelRenderer Renderer, ContentControl Host)> pluginPanels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginPanelDefinition> pluginPendingPanels = new(StringComparer.Ordinal);
    private readonly object pluginEventLock = new();
    private readonly DispatcherTimer pluginUiTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly SemaphoreSlim pluginWorkspaceGate = new(1, 1);
    private static readonly JsonSerializerOptions PluginJson = new(JsonSerializerDefaults.Web);
    private bool CanRunPluginCommand => !closing && !closed &&
        (pluginWorkspace is not null || pluginApplication is not null) && pluginInvocationCancellation is null && aiCancellation is null && !projectActionsBusy;

    private PluginWorkspaceSession? FindPluginSession(string id) => pluginApplication?.IsPluginRunning(id) == true
        ? pluginApplication : pluginWorkspace?.IsPluginRunning(id) == true ? pluginWorkspace : null;

    private PluginActiveContribution[] ActivePluginContributions
    {
        get
        {
            // 会话清单会保留已退出宿主的贡献，不能把这些入口重新放回工具栏或命令面板。
            PluginActiveContribution[] contributions = [.. pluginApplication?.Contributions ?? [], .. pluginWorkspace?.Contributions ?? []];
            return contributions.Where(active => !pluginStopped.Contains(active.Id) && FindPluginSession(active.Id) is not null).ToArray();
        }
    }

    private bool CanRunPlugin(string id) => CanRunPluginCommand && !pluginStopped.Contains(id) && FindPluginSession(id) is not null;

    private void InitializePlugins()
    {
        services.ProjectClocks.HasPendingChangesAsync = (root, token) => Dispatcher.InvokeAsync(() =>
            projectDirectory == root && (editorDocuments.Any(document => document.Source.RelativePath == "device.mcuconfig" && document.IsDirty) ||
                pluginPanels.Values.SelectMany(panel => panel.Renderer.ConfigurationViews).Any(view => view.HasChanges)),
            DispatcherPriority.Normal, token).Task;
        PluginManager.Attach(services.PluginManager, PluginCatalog, PluginDetails);
        PluginCatalog.ToolsButton.Click += PluginTools_Click;
        PluginCatalog.HideButton.Click += HideProjectPanel_Click;
        PluginManager.ShowDetails = row =>
        {
            pluginDetailTitle.Text = "插件 · " + row.DisplayName;
            pluginDetailTitle.MaxWidth = 260;
            pluginDetailTitle.TextTrimming = TextTrimming.CharacterEllipsis;
            pluginDetailTitle.ToolTip = row.IdentityText;
            ShowDocument(PluginDetailTab);
        };
        PluginManager.OpenActivity = id =>
        {
            if (pluginActivities.TryGetValue(id, out var activity))
            {
                ShowPluginActivity(id, activity.Tab);
                return;
            }
            // 旧式面板没有独立的活动入口，定位到该插件实际挂载的面板或开窗按钮。
            ShowDocument(ExtensionsTab);
            Dispatcher.BeginInvoke(() =>
            {
                var panel = pluginPanels.FirstOrDefault(p => p.Key.StartsWith(id + "/", StringComparison.Ordinal));
                FrameworkElement target = panel.Key is null ? PluginManager.PanelsHost
                    : pluginWindows.TryGetValue(panel.Key, out var surface) ? surface.Launcher : panel.Value.Host;
                target.BringIntoView(new Rect(0, 0, target.ActualWidth, Math.Min(80, target.ActualHeight)));
            }, DispatcherPriority.Loaded);
        };
        PluginManager.ShowTools = log =>
        {
            ShowDocument(ExtensionsTab);
            if (log)
            {
                PluginManager.LogSection.IsExpanded = true;
                Dispatcher.BeginInvoke(() => PluginManager.DiagnosticLog.BringIntoView(), DispatcherPriority.Loaded);
            }
            else
            {
                ExtensionsScroll.ScrollToTop();
            }
        };
        PluginManager.WorkspaceChangedAsync = ReloadPluginSessionsAsync;
        PluginManager.CancelCommandRequested = () => pluginInvocationCancellation?.Cancel();
        PluginManager.ShowSettingsRequestedAsync = id => ShowPluginSettingsAsync(id);
        PluginManager.ShowDebugRequestedAsync = id => ShowPluginDebugAdaptersAsync(id);
        services.PluginManager.Changed += PluginCatalog_Changed;
        var palette = new PluginUiCommand(() =>
        {
            return ShowPaletteAsync();
        }, () => !closing && !closed);
        InputBindings.Add(new KeyBinding(palette, new KeyGesture(Key.P, ModifierKeys.Control | ModifierKeys.Shift)));
        pluginUiTimer.Tick += (_, _) =>
        {
            RefreshPluginCommandState();
            FlushPluginPanels();
            FlushPluginDocumentEvents();
            RefreshPluginCatalogIfChanged();
        };
        pluginUiTimer.Start();
        if (sourceContextMenu is not null)
        {
            sourceContextMenu.Opened += (_, _) => RefreshPluginCommandState();
        }
        if (explorerMenu is not null)
        {
            explorerMenu.Opened += (_, _) => RefreshPluginCommandState();
        }
    }

    private TextBlock pluginDetailTitle = null!;

    private void PluginTools_Click(object sender, RoutedEventArgs e) => PluginManager.ShowTools?.Invoke(false);

    private void JumpPluginTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string section })
        {
            return;
        }
        switch (section)
        {
            case "Commands":
                PluginManager.FocusCommandFilter();
                return;
            case "Log":
                PluginManager.ShowTools?.Invoke(true);
                return;
        }
        var heading = section switch
        {
            "Tools" => ToolsHeading,
            "Skills" => SkillsHeading,
            "Decode" => DecodeHeading,
            _ => null
        };
        if (heading is null)
        {
            return;
        }
        // 明确将节标题定位在视口上沿，否则屏幕底端已露出的标题不会带出下方操作。
        ExtensionsScroll.ScrollToVerticalOffset(ExtensionsScroll.VerticalOffset + heading.TranslatePoint(new Point(), ExtensionsScroll).Y);
    }

    private async Task ReloadPluginWorkspaceAsync(CancellationToken token)
    {
        await pluginWorkspaceGate.WaitAsync(token);
        try
        {
            await StopPluginWorkspaceCoreAsync();
            await EnsureApplicationPluginsAsync(token);
            if (closing || closed || projectDirectory is not { } project)
            {
                return;
            }
            var generation = pluginGeneration;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            pluginWorkspaceCancellation = cancellation;
            var authorizer = new DesktopMcpAuthorizer(this,
                candidate => IsCurrentPluginProject(candidate, generation) && aiCancellation is null && !projectActionsBusy,
                async (request, requestToken) =>
                {
                    ShowDocument(ExtensionsTab);
                    return await PluginManager.RequestApprovalAsync(request,
                        () => IsCurrentPluginProject(project, generation) && aiCancellation is null && !projectActionsBusy, requestToken);
                });
            pluginBroker = new PluginWorkspaceBroker(services, project, authorizer,
                () => Dispatcher.InvokeAsync(() => editorDocuments.Any(document => document.IsDirty)).Task,
                new DesktopPluginEditorAccess(
                    async (relative, editorToken) => await Dispatcher.InvokeAsync(() =>
                    {
                        editorToken.ThrowIfCancellationRequested();
                        return IsCurrentPluginProject(project, generation) && FindEditor(relative) is { } document
                            ? new PluginEditorSnapshot(document.Source.RelativePath, document.Buffer.Text, document.IsDirty, document.Source.DiskHash)
                            : null;
                    }, DispatcherPriority.Normal, editorToken),
                    async (relative, line, column, editorToken) => await Dispatcher.InvokeAsync(async () =>
                    {
                        editorToken.ThrowIfCancellationRequested();
                        if (!IsCurrentPluginProject(project, generation))
                        {
                            return;
                        }
                        await OpenSourceAsync(relative, editorToken);
                        if (IsCurrentPluginProject(project, generation))
                        {
                            ShowMarkdownSourceForNavigation();
                            var targetLine = SourceEditor.Document.GetLineByNumber(Math.Clamp(line, 1, SourceEditor.Document.LineCount));
                            SourceEditor.CaretOffset = targetLine.Offset + Math.Clamp(column - 1, 0, targetLine.Length);
                            SourceEditor.ScrollToLine(targetLine.LineNumber);
                            SourceEditor.Focus();
                        }
                    }, DispatcherPriority.Normal, editorToken).Task.Unwrap()));
            var broker = pluginBroker;
            broker.OperationCompleted += (_, completed) =>
            {
                if (IsPluginWriteTool(completed.Tool))
                {
                    Dispatcher.BeginInvoke(async () =>
                    {
                        try
                        {
                            await SynchronizePluginEditorsAsync(project, generation);
                        }
                        catch (Exception error)
                        {
                            PluginManager.Log(error.ToString());
                        }
                    });
                }
            };
            var workspace = await services.PluginManager.OpenWorkspaceAsync(project,
                broker.CallAsync, cancellation.Token);
            if (!IsCurrentPluginProject(project, generation))
            {
                await workspace.DisposeAsync();
                return;
            }
            pluginWorkspace = workspace;
            workspace.Changed += PluginWorkspace_Changed;
            RebuildPluginCommandUi();
            RefreshPluginContributionActions();
            await InitializePluginProductivityAsync(workspace, cancellation.Token);
            foreach (var (key, panel) in workspace.LatestPanels)
            {
                UpdatePluginPanel(key, panel);
            }
            foreach (var diagnostic in workspace.Diagnostics)
            {
                PluginManager.Log(diagnostic);
            }
            PluginManager.WorkspaceHint.Text = workspace.Contributions.Count == 0
                ? "当前工程没有匹配且已启用的插件；已安装插件可在管理页查看。"
                : $"已加载 {workspace.Contributions.Count} 个插件；" + (pluginActivities.Count > 0
                    ? $"其中 {pluginActivities.Count} 个在左侧注册了独立入口。" : "面板显示在此页面。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await StopPluginWorkspaceCoreAsync();
            throw;
        }
        catch (Exception error)
        {
            PluginManager.Log(error.ToString());
            PluginManager.WorkspaceHint.Text = "插件会话加载失败：" + error.Message;
            await StopPluginWorkspaceCoreAsync();
        }
        finally
        {
            pluginWorkspaceGate.Release();
        }
    }

    private void PluginCatalog_Changed(object? sender, EventArgs e) => Interlocked.Exchange(ref pluginCatalogDirty, 1);

    private async void RefreshPluginCatalogIfChanged()
    {
        if (closing || closed || pluginCatalogRefreshing || PluginManager.IsOperating ||
            Interlocked.Exchange(ref pluginCatalogDirty, 0) == 0)
        {
            return;
        }
        pluginCatalogRefreshing = true;
        try
        {
            await PluginManager.RefreshAsync();
        }
        catch (Exception error)
        {
            PluginManager.Log(error.ToString());
        }
        finally
        {
            pluginCatalogRefreshing = false;
        }
    }

    private void AddPluginContributions(IReadOnlyList<PluginActiveContribution> contributions)
    {
        foreach (var active in contributions)
        {
            AddPluginActivity(active);
            var owner = FindPluginSession(active.Id);
            foreach (var definition in active.Contribution.Commands)
            {
                var command = new PluginUiCommand(
                    () => InvokePluginCommandAsync(active.Id, definition.Id, CapturePluginCommandContext(active.Id)),
                    () => ReferenceEquals(owner, FindPluginSession(active.Id)) && CanRunPlugin(active.Id));
                pluginCommands.Add(command);
                var caption = active.Manifest.DisplayName + " · " + definition.Title;
                var shortcut = RegisterPluginShortcut(definition.Shortcut, caption, command, active.Id);
                if (shortcut is not null)
                {
                    pluginShortcuts[(active.Id, definition.Id)] = shortcut;
                }
                var button = new Button { Content = caption, Tag = active.Id, Command = command, ToolTip = shortcut };
                PluginManager.CommandsHost.Children.Add(button);
                switch (definition.Placement)
                {
                    case "toolbar":
                    case "status":
                        PluginToolbar.Children.Add(new Button { Content = definition.Title, Command = command, ToolTip = shortcut is null ? caption : caption + "  " + shortcut, Padding = new Thickness(8, 4, 8, 4) });
                        break;
                    case "editorContext":
                    case "editor":
                        AddContext(sourceContextMenu, caption, command, shortcut);
                        break;
                    case "projectContext":
                    case "project":
                        AddContext(explorerMenu, caption, command, shortcut);
                        break;
                }
            }
            foreach (var panel in active.Contribution.Panels)
            {
                var key = active.Id + "/" + panel.Id;
                if (!pluginPanels.ContainsKey(key))
                {
                    UpdatePluginPanel(key, panel);
                }
            }
        }
        PluginManager.FilterCommands();
        RefreshPluginCommandState();
    }

    private string? PluginShortcutHint(string pluginId, PluginCommandDefinition command) =>
        pluginShortcuts.GetValueOrDefault((pluginId, command.Id));

    private void AddContext(ContextMenu? menu, string title, PluginUiCommand command, string? shortcut)
    {
        if (menu is null)
        {
            return;
        }
        var item = new MenuItem { Header = "插件 · " + title, Command = command, InputGestureText = shortcut ?? "" };
        menu.Items.Add(item);
        pluginContextItems.Add(item);
    }

    // 菜单、文档操作及编辑器在 PreviewKeyDown 处理的按键不会出现在 InputBindings 中。
    private static bool IsReservedPluginShortcut(KeyGesture gesture)
    {
        if (gesture.Key is Key.F5 or Key.F7 or Key.F9 or Key.F10 or Key.F11 or Key.F12)
        {
            return true;
        }
        return gesture.Modifiers switch
        {
            ModifierKeys.None => true,
            ModifierKeys.Alt => gesture.Key is Key.F or Key.E or Key.V or Key.B or Key.D or Key.T or Key.H
                or Key.OemBackslash or Key.Oem5 or Key.D1 or Key.D4 or Key.Left or Key.Right or Key.F4,
            ModifierKeys.Shift => gesture.Key == Key.F3,
            ModifierKeys.Control => gesture.Key is Key.S or Key.O or Key.N or Key.C or Key.V or Key.X or Key.Z or Key.Y or Key.A
                or Key.W or Key.F or Key.H or Key.Tab or Key.Oem3 or Key.Space or Key.OemQuestion or Key.Divide,
            ModifierKeys.Control | ModifierKeys.Shift => gesture.Key is Key.S or Key.W or Key.F or Key.H or Key.Tab or Key.Z or Key.X
                or Key.Space or Key.OemOpenBrackets or Key.OemCloseBrackets or Key.OemMinus or Key.OemPlus,
            ModifierKeys.Control | ModifierKeys.Alt => gesture.Key == Key.S,
            _ => false
        };
    }

    private string? RegisterPluginShortcut(string? shortcut, string caption, PluginUiCommand command, string? pluginId = null)
    {
        if (string.IsNullOrWhiteSpace(shortcut))
        {
            return null;
        }
        try
        {
            if (new KeyGestureConverter().ConvertFromInvariantString(shortcut) is not KeyGesture gesture ||
                IsReservedPluginShortcut(gesture) ||
                InputBindings.OfType<KeyBinding>().Any(binding => binding.Key == gesture.Key && binding.Modifiers == gesture.Modifiers))
            {
                PluginManager.Log($"未绑定快捷键 {shortcut}：与工作台保留操作冲突（{caption}）。");
                return null;
            }
            var binding = new KeyBinding(command, gesture);
            InputBindings.Add(binding);
            pluginBindings.Add(binding);
            if (pluginId is not null)
            {
                pluginBindingOwners[binding] = pluginId;
            }
            return shortcut;
        }
        catch (Exception error) when (error is FormatException or ArgumentException or NotSupportedException)
        {
            PluginManager.Log($"快捷键 {shortcut} 无效：{error.Message}");
            return null;
        }
    }

    private JsonElement CapturePluginCommandContext(string? pluginId = null) =>
        pluginId is not null && ReferenceEquals(FindPluginSession(pluginId), pluginApplication)
        ? JsonSerializer.SerializeToElement(new
        {
        }) : JsonSerializer.SerializeToElement(new
        {
            relativePath = activeEditor?.Source.RelativePath,
            selectionStart = activeEditor is null ? 0 : SourceEditor.SelectionStart,
            selectionLength = activeEditor is null ? 0 : SourceEditor.SelectionLength,
            projectEntryRelativePath = explorerMenuEntry?.RelativePath
        });

    private async Task InvokePluginCommandAsync(string pluginId, string commandId, JsonElement arguments)
    {
        if (!CanRunPlugin(pluginId) || FindPluginSession(pluginId) is not { } workspace)
        {
            return;
        }
        // 从管理页或命令面板调用时展示结果页面；编辑器和工程上下文命令保留原有焦点。
        if (pluginActivities.TryGetValue(pluginId, out var activity) && workspace.Contributions.Any(active =>
            active.Id == pluginId && active.Contribution.Panels.Length > 0 && active.Contribution.Commands.Any(command =>
                command.Id == commandId && command.Placement is "tools" or "palette")))
        {
            ShowPluginActivity(pluginId, activity.Tab);
        }
        var lifetime = ReferenceEquals(workspace, pluginApplication) ? pluginApplicationCancellation : pluginWorkspaceCancellation;
        if (lifetime is null)
        {
            return;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pluginInvocationCancellation = cancellation;
        pluginInvocationSession = workspace;
        RefreshPluginCommandState();
        try
        {
            pluginInvocationTask = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("action", out var action) && action.GetString() == "generate" &&
                workspace.Contributions.Any(active => active.Id == pluginId && active.Manifest.Capabilities.Contains("mcuCodeGenerationV1", StringComparer.Ordinal))
                ? GenerateMcuCodeAsync(workspace, pluginId, commandId, cancellation.Token)
                : arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("action", out var saveAction) && saveAction.GetString() == "save" &&
                    workspace.Contributions.Any(active => active.Id == pluginId && active.Manifest.Capabilities.Contains("mcuConfigurationSaveV1", StringComparer.Ordinal))
                ? SaveMcuConfigurationAsync(workspace, pluginId, commandId, cancellation.Token)
                : workspace.InvokeAsync(pluginId, "command", commandId, arguments, cancellation.Token);
            await pluginInvocationTask;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            PluginManager.Log("插件命令已取消。");
        }
        catch (Exception error)
        {
            PluginManager.Log(error.ToString());
        }
        finally
        {
            // 命令结束前先应用已到达的面板，避免重新启用按键后才用旧结果覆盖下一次输入。
            FlushPluginPanels();
            pluginInvocationCancellation = null;
            pluginInvocationSession = null;
            RefreshPluginCommandState();
        }
    }

    private void PluginWorkspace_Changed(object? sender, PluginWorkspaceEvent update)
    {
        bool Current() => !closing && !closed && sender is PluginWorkspaceSession &&
            (ReferenceEquals(sender, pluginWorkspace) || ReferenceEquals(sender, pluginApplication));
        if (!Current())
        {
            return;
        }
        if (update.Kind == "panel")
        {
            try
            {
                var panel = update.Payload.Deserialize<PluginPanelDefinition>(PluginJson) ?? throw new InvalidDataException("插件面板数据为空。");
                lock (pluginEventLock)
                {
                    if (Current())
                    {
                        pluginPendingPanels[update.PluginId + "/" + panel.Id] = panel;
                    }
                }
            }
            catch (Exception error)
            {
                Dispatcher.BeginInvoke(() => PluginManager.Log(error.ToString()));
            }
        }
        else
        {
            Dispatcher.BeginInvoke(async () =>
            {
                if (Current())
                {
                    if (update.Kind is "stopped" or "crashed")
                    {
                        pluginStopped.Add(update.PluginId);
                        foreach (var key in pluginPanels.Keys.Where(key => key.StartsWith(update.PluginId + "/", StringComparison.Ordinal)).ToArray())
                        {
                            if (pluginPanels[key].Host.Parent is Panel parent)
                            {
                                parent.Children.Remove(pluginPanels[key].Host);
                            }
                            pluginPanels.Remove(key);
                        }
                        RemovePluginActivity(update.PluginId);
                        RebuildPluginCommandUi();
                        if (ReferenceEquals(sender, pluginWorkspace) && pluginBroker is { } broker)
                        {
                            try
                            {
                                await broker.StopPluginAsync(update.PluginId);
                            }
                            catch (Exception error)
                            {
                                PluginManager.Log(error.ToString());
                            }
                        }
                    }
                    PluginManager.Log(update.PluginId + " · " + update.Kind + " · " + update.Payload.GetRawText());
                }
            });
        }
    }

    private void FlushPluginPanels()
    {
        KeyValuePair<string, PluginPanelDefinition>[] pending;
        lock (pluginEventLock)
        {
            pending = pluginPendingPanels.ToArray();
            pluginPendingPanels.Clear();
        }
        foreach (var (key, panel) in pending)
        {
            try
            {
                UpdatePluginPanel(key, panel);
            }
            catch (Exception error)
            {
                PluginManager.Log(error.ToString());
            }
        }
    }

    private void UpdatePluginPanel(string key, PluginPanelDefinition panel)
    {
        if (pluginStopped.Contains(key[..key.IndexOf('/')]))
        {
            return;
        }
        if (!pluginPanels.TryGetValue(key, out var existing))
        {
            var pluginId = key[..key.IndexOf('/')];
            var owner = FindPluginSession(pluginId);
            var ownerGeneration = pluginGeneration;
            // 应用级面板随宿主保留，切换工程只使工程级面板失效。重载同 ID 插件仍需拒绝旧界面的操作。
            bool CurrentSession() => owner is not null && (owner.IsApplicationSession || ownerGeneration == pluginGeneration) &&
                ReferenceEquals(owner, FindPluginSession(pluginId));
            static InvalidOperationException StalePanel() => new("插件会话已切换，旧界面操作已取消。");
            existing = (new PluginPanelRenderer((command, arguments) => CurrentSession()
                ? InvokePluginCommandAsync(pluginId, command, arguments)
                : Task.FromException(StalePanel()), PluginManager.Log), new ContentControl());
            existing.Renderer.OpenProjectAsync = target => CurrentSession()
                ? OpenPluginProjectAsync(pluginId, target) : Task.FromException(StalePanel());
            existing.Renderer.InvokeCalculatorAsync = (command, arguments) => CurrentSession()
                ? InvokeCalculatorPanelAsync(pluginId, command, arguments) : Task.FromException<JsonElement>(StalePanel());
            existing.Renderer.CreateAppearanceView = value => CreatePluginAppearanceView(pluginId, owner, value);
            pluginPanels.Add(key, existing);
        }
        existing.Host.Content = existing.Renderer.Render(panel);
        PlacePluginPanel(key, key[..key.IndexOf('/')], panel, existing.Host);
        existing.Renderer.SetEnabled(CanRunPlugin(key[..key.IndexOf('/')]));
        QueueManagedClockRefresh();
    }

    private void RefreshPluginCommandState()
    {
        PluginManager.SetCommandRunning(pluginInvocationCancellation is not null);
        foreach (var command in pluginCommands)
        {
            command.Refresh();
        }
        foreach (var (key, panel) in pluginPanels)
        {
            panel.Renderer.SetEnabled(CanRunPlugin(key[..key.IndexOf('/')]));
        }
    }

    private bool IsCurrentPluginProject(string project, int generation) => !closing && !closed && generation == pluginGeneration &&
        string.Equals(projectDirectory, project, StringComparison.OrdinalIgnoreCase);

    private static bool IsPluginWriteTool(string tool) => tool is "project_edit_file" or "project_patch_file" or
        "project_create_file" or "project_create_directory" or "external_project_copy" or "git_checkout" or "git_restore" or "ag32_pin_mapping_enable";

    private async Task SynchronizePluginEditorsAsync(string project, int generation)
    {
        if (!IsCurrentPluginProject(project, generation))
        {
            return;
        }
        var review = await ResynchronizeProjectFilesAsync();
        if (IsCurrentPluginProject(project, generation))
        {
            if (currentProjectManifest is not null && Ag32DeviceCatalog.Find(currentProjectManifest.DeviceId)?.CanMap == true)
            {
                await RefreshAg32PinMappingStatusAsync(CancellationToken.None);
            }
            Status.Text = review ? "插件写入完成，磁盘冲突的编辑内容已保留，请核对标签。" : "插件写入完成，工程文件已统一同步。";
        }
    }
    private async Task StopPluginWorkspaceAsync()
    {
        pluginWorkspaceCancellation?.Cancel();
        await pluginWorkspaceGate.WaitAsync();
        try
        {
            await StopPluginWorkspaceCoreAsync();
        }
        finally
        {
            pluginWorkspaceGate.Release();
        }
    }

    private async Task StopPluginWorkspaceCoreAsync()
    {
        await ClearPluginDebugViewsAsync();
        if (pluginWorkspace is { } previous)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await previous.PublishWorkspaceEventAsync("project.closing", new
                {
                    project = Path.GetFileName(previous.Project)
                }, deadline.Token);
            }
            catch (Exception error)
            {
                PluginManager.Log(error.ToString());
            }
        }
        pendingDocumentEvents.Clear();
        pluginGeneration++;
        pluginWorkspaceCancellation?.Cancel();
        var workspace = pluginWorkspace;
        var ownsInvocation = workspace is not null && ReferenceEquals(pluginInvocationSession, workspace);
        if (ownsInvocation)
        {
            pluginInvocationCancellation?.Cancel();
        }
        pluginWorkspace = null;
        RefreshPluginContributionActions();
        if (workspace is not null)
        {
            workspace.Changed -= PluginWorkspace_Changed;
            try
            {
                await workspace.DisposeAsync();
            }
            catch (Exception error)
            {
                // 一个宿主清理失败不能留下另一个宿主的快捷键、审批或设备观察会话。
                PluginManager.Log(error.ToString());
            }
        }
        try
        {
            if (ownsInvocation)
            {
                await pluginInvocationTask;
            }
        }
        catch (Exception error)
        {
            PluginManager.Log(error.ToString());
        }
        if (pluginBroker is not null)
        {
            try
            {
                await pluginBroker.DisposeAsync();
            }
            catch (Exception error)
            {
                PluginManager.Log(error.ToString());
            }
            pluginBroker = null;
        }
        pluginWorkspaceCancellation?.Dispose();
        pluginWorkspaceCancellation = null;
        RemovePluginSessionUi(workspace);
        if (pluginApplication is null || pluginApplication.Contributions.Count == 0)
        {
            pluginPanels.Clear();
            PluginManager.PanelsHost.Children.Clear();
            ClearPluginActivities();
            pluginStopped.Clear();
            lock (pluginEventLock)
            {
                pluginPendingPanels.Clear();
            }
        }
        RebuildPluginCommandUi();
        PluginManager.WorkspaceHint.Text = pluginApplication?.Contributions.Count > 0
            ? "应用级插件已加载，无需打开工程。" : "应用级插件在启动时加载；工程插件在打开工程后加载。";
    }

    private void RebuildPluginCommandUi()
    {
        foreach (var binding in pluginBindings)
        {
            InputBindings.Remove(binding);
        }
        foreach (var item in pluginContextItems)
        {
            sourceContextMenu?.Items.Remove(item);
            explorerMenu?.Items.Remove(item);
        }
        pluginBindings.Clear();
        pluginBindingOwners.Clear();
        pluginShortcuts.Clear();
        pluginContextItems.Clear();
        pluginCommands.Clear();
        PluginToolbar.Children.Clear();
        PluginManager.CommandsHost.Children.Clear();
        AddPluginContributions(ActivePluginContributions);
        RefreshPluginContributionActions();
    }

    private void RemovePluginSessionUi(PluginWorkspaceSession? session)
    {
        if (session is null)
        {
            return;
        }
        foreach (var active in session.Contributions)
        {
            pluginStopped.Remove(active.Id);
            foreach (var key in pluginPanels.Keys.Where(key => key.StartsWith(active.Id + "/", StringComparison.Ordinal)).ToArray())
            {
                if (pluginPanels[key].Host.Parent is Panel parent)
                {
                    parent.Children.Remove(pluginPanels[key].Host);
                }
                pluginPanels.Remove(key);
            }
            lock (pluginEventLock)
            {
                foreach (var key in pluginPendingPanels.Keys.Where(key => key.StartsWith(active.Id + "/", StringComparison.Ordinal)).ToArray())
                {
                    pluginPendingPanels.Remove(key);
                }
            }
            RemovePluginActivity(active.Id);
        }
    }
}
