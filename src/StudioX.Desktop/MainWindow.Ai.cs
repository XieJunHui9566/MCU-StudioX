namespace StudioX.Desktop;

using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StudioX.Application;
using StudioX.Application.Mcp;
using StudioX.Foundation;

public partial class MainWindow
{
    private CancellationTokenSource? aiCancellation;
    private AiAgentSteeringQueue? aiSteering;
    private readonly ConcurrentQueue<(int Generation, string Message)> aiAppliedSteering = new();
    private AiSettings? aiDisplaySettings;
    private bool aiApiConfigured;
    private Task aiThinkingSaveTask = Task.CompletedTask;
    private int aiThinkingSaveGeneration;
    private bool aiConversationPickerUpdating;
    private bool aiThinkingSliderUpdating;
    private bool aiConversationLoading;
    private bool aiConversationOperationBusy;
    private bool aiCollapsedOutline;
    private double savedAiSidebarWidth = 360;

    private AiConversationController? aiConversationController;
    private AiMcpSessionCoordinator? aiMcpCoordinator;

    private AiConversationController AiConversations => aiConversationController ??= new(services.AiConversations);
    private int aiProjectGeneration => AiConversations.Generation;

    private AiMcpSessionCoordinator AiMcpCoordinator => aiMcpCoordinator ??= new(
        IsCurrentAiEditorProject, CreateAiMcpSessionAsync, Log);

    private Task<StudioXMcpSession> GetAiMcpSessionAsync(string project, int generation, CancellationToken token) =>
        AiMcpCoordinator.GetAsync(project, generation, token);

    private async Task<StudioXMcpSession> CreateAiMcpSessionAsync(
        string project, int generation, CancellationToken token)
    {
        var authorizer = new DesktopMcpAuthorizer(this, candidate => IsCurrentAiEditorProject(candidate, generation),
            (request, approvalToken) => RequestAiMcpApprovalAsync(request, generation, approvalToken));
        agentEditorSession = CreateAgentEditorSession(project, generation, authorizer);
        var tools = new StudioXMcpTools(services, project, authorizer, AiHasUnsavedDocumentsAsync, agentEditor: agentEditorSession);
        try
        {
            return await StudioXMcpSession.CreateAsync(tools, token);
        }
        catch
        {
            await tools.DisposeAsync();
            throw;
        }
    }

    private Task<bool> AiHasUnsavedDocumentsAsync() => Dispatcher.CheckAccess()
        ? Task.FromResult(HasUnsavedAiProjectChanges())
        : Dispatcher.InvokeAsync(HasUnsavedAiProjectChanges).Task;

    private bool HasUnsavedAiProjectChanges() => InterconnectDocument is { HasDraft: true } or { Busy: true } ||
        editorDocuments.Any(session => session.IsDirty) ||
        (ag32PinPlanProject == projectDirectory && Ag32PinMapping.ExistingPlanner is { HasChanges: true });

    private void QueueAiMcpSessionDisposal()
    {
        CancelAiApprovals();
        aiMcpCoordinator?.QueueDisposal();
        ClearAgentWorkspace();
    }

    private async Task DisposeAiMcpSessionAsync()
    {
        aiCancellation?.Cancel();
        CancelAiApprovals();
        if (aiMcpCoordinator is not null)
        {
            await aiMcpCoordinator.DisposeAsync();
        }
    }

    private async void AiAssistant_Click(object sender, RoutedEventArgs e)
    {
        if (AiSidebar.Visibility == Visibility.Visible)
        {
            HideAiSidebar();
            return;
        }
        await ShowAiSidebarAsync();
    }

    private async void AiSettingsMenu_Click(object sender, RoutedEventArgs e)
    {
        CancelInlineCompletion();
        if (aiCancellation is not null || aiConversationOperationBusy)
        {
            Status.Text = "请先停止当前 AI 请求。";
            return;
        }
        CloseAiPopups();
        try
        {
            await aiThinkingSaveTask;
            var settings = await services.AiSettings.LoadForEditAsync();
            var dialog = CreateAiSettingsWindow(settings);
            dialog.ShowDialog();
            await RefreshAiConfigurationAsync();
        }
        catch (Exception ex)
        {
            Status.Text = "打开 AI 接口设置失败：" + ex.Message;
        }
    }

    private void AiClose_Click(object sender, RoutedEventArgs e) => HideAiSidebar();

    private AiSettingsWindow CreateAiSettingsWindow(AiSettings settings) =>
        new(services.AiSettings, services.AiCredentials, services.WebCredentials, settings,
            services.EspressifDocumentation, services.AiMcp)
        {
            Owner = this
        };

    private void CloseAiPopups()
    {
        AiHistoryPopup.IsOpen = false;
        AiModelPopup.IsOpen = false;
    }

    private void AiHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        AiModelPopup.IsOpen = false;
        AiHistoryPopup.IsOpen = !AiHistoryPopup.IsOpen;
        if (AiHistoryPopup.IsOpen)
        {
            AiHistoryPopup.Child?.Focus();
        }
    }

    private void AiModelButton_Click(object sender, RoutedEventArgs e)
    {
        AiHistoryPopup.IsOpen = false;
        AiModelPopup.IsOpen = !AiModelPopup.IsOpen;
        if (AiModelPopup.IsOpen)
        {
            AiModelPopup.Child?.Focus();
        }
    }

    private void AiPopup_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }
        CloseAiPopups();
        AiPromptInput.Focus();
        e.Handled = true;
    }

    private void RevealAiSidebar()
    {
        if (AiSidebar.Visibility != Visibility.Visible)
        {
            AiSidebarColumn.Width = new GridLength(savedAiSidebarWidth);
            AiSidebarSplitterColumn.Width = new GridLength(5);
            AiSidebar.Visibility = AiSidebarSplitter.Visibility = Visibility.Visible;
            if (OutlinePanel.Visibility == Visibility.Visible)
            {
                SetOutlineVisible(false, false);
                aiCollapsedOutline = true;
            }
            AiToggleButton.ToolTip = "收起右侧 AI 助手";
            System.Windows.Automation.AutomationProperties.SetName(AiToggleButton, "收起右侧 AI 助手");
        }
    }

    private async Task ShowAiSidebarAsync()
    {
        RevealAiSidebar();
        await RefreshAiConfigurationAsync();
        if (AiPromptPanel.Visibility == Visibility.Visible)
        {
            AiPromptInput.Focus();
        }
    }

    private async Task RefreshAiConfigurationAsync()
    {
        try
        {
            var settings = await services.AiSettings.LoadAsync();
            ApplyAiConfiguration(settings, services.AiCredentials.HasApiKey(settings.BaseUrl));
        }
        catch (Exception ex)
        {
            aiDisplaySettings = null;
            aiApiConfigured = false;
            ConfigureInlineCompletion(null);
            AiTranscript.Visibility = AiStatus.Visibility = Visibility.Visible;
            AiEmptyHint.Visibility = AiPromptPanel.Visibility = Visibility.Collapsed;
            AiUnconfiguredHint.Text = "API 设置不可用";
            AiUnconfiguredHint.Visibility = AiTranscriptItems.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Status.Text = "读取 AI 设置失败：" + ex.Message;
            UpdateAiConversationButtons();
        }
    }

    private void ApplyAiConfiguration(AiSettings settings, bool configured)
    {
        var wasConfigured = aiApiConfigured;
        aiDisplaySettings = settings;
        aiApiConfigured = configured;
        ConfigureInlineCompletion(configured ? settings : null);
        AiPopupModelName.Text = settings.Model;
        AiTranscript.Visibility = Visibility.Visible;
        AiUnconfiguredHint.Text = "未配置 API";
        UpdateAiEmptyHint();
        AiStatus.Visibility = Visibility.Visible;
        AiPromptPanel.Visibility = configured || AiPromptInput.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        aiThinkingSliderUpdating = true;
        AiThinkingSlider.Value = settings.ReasoningEffort switch
        {
            "none" => 0,
            "low" => 1,
            "max" => 3,
            _ => 2
        };
        aiThinkingSliderUpdating = false;
        UpdateAiThinkingLabel();
        var reasoningSupported = AiSettingsService.SupportsReasoningEffort(settings);
        AiThinkingHint.Text = reasoningSupported ? "关闭     ·     低     ·     高     ·     最大" : "当前接口未声明思考强度支持";
        UpdateAiContextMeter(settings, AiConversations.Active?.LastPromptTokens,
            AiConversations.Active is { Turns.Count: > 0 },
            AiConversations.Active?.LastPromptCacheHitTokens,
            AiConversations.Active?.LastPromptCacheMissTokens);
        if (!configured)
        {
            AiStatus.Text = "配置 API Key 后即可发送。已有对话仍可查看。";
        }
        else if (!wasConfigured && AiPromptInput.Text.Length > 0)
        {
            AiStatus.Text = "草稿未发送，请审阅后发送。";
        }
        UpdateAiConversationButtons();
    }

    private void HideAiSidebar()
    {
        if (AiSidebar.Visibility != Visibility.Visible)
        {
            return;
        }
        CloseAiPopups();
        savedAiSidebarWidth = Math.Clamp(AiSidebarColumn.Width.Value, 320, 620);
        AiSidebar.Visibility = AiSidebarSplitter.Visibility = Visibility.Collapsed;
        AiSidebarColumn.Width = AiSidebarSplitterColumn.Width = new GridLength(0);
        AiToggleButton.ToolTip = "打开右侧 AI 助手";
        System.Windows.Automation.AutomationProperties.SetName(AiToggleButton, "打开右侧 AI 助手");
        if (aiCollapsedOutline && outlinePreferred && EditorSurface.ActualWidth >= 650 && OutlinePanel.Visibility == Visibility.Collapsed)
        {
            SetOutlineVisible(true, false);
        }
        aiCollapsedOutline = false;
    }

    private async void AiSend_Click(object sender, RoutedEventArgs e) => await SendAiMessageAsync();

    private async Task SendAiMessageAsync()
    {
        if (aiConversationLoading || aiConversationOperationBusy || AiConversations.SaveFailed)
        {
            return;
        }
        if (aiCancellation is not null)
        {
            if (!aiCancellation.IsCancellationRequested)
            {
                QueueAiSteeringFromComposer();
            }
            return;
        }
        if (projectDirectory is not { } project)
        {
            AiStatus.Text = "请先创建或打开工程。";
            return;
        }
        var original = AiPromptInput.Text;
        var prompt = original.Trim();
        if (prompt.Length == 0)
        {
            AiStatus.Text = "请输入问题或任务。";
            return;
        }
        if (prompt.Length > 4_000)
        {
            AiStatus.Text = "单次提问不能超过 4,000 字符。";
            return;
        }
        var generation = aiProjectGeneration;
        using var cancellation = new CancellationTokenSource();
        bool Current() => IsCurrentAiEditorProject(project, generation);
        bool ReadyToSend()
        {
            cancellation.Token.ThrowIfCancellationRequested();
            if (!Current())
            {
                return false;
            }
            if (AiPromptInput.Text == original)
            {
                return true;
            }
            AiStatus.Text = "准备期间输入已变化，本次未发送。请核对草稿后再发送。";
            return false;
        }

        AiSettings settings;
        AiConversation conversation;
        var ready = false;
        aiConversationOperationBusy = true;
        aiCancellation = cancellation;
        AiCancelButton.IsEnabled = true;
        AiCancelButton.Visibility = Visibility.Visible;
        CloseAiPopups();
        UpdateAiConversationButtons();
        try
        {
            await aiThinkingSaveTask.WaitAsync(cancellation.Token);
            if (!ReadyToSend())
            {
                return;
            }
            settings = await services.AiSettings.LoadAsync(cancellation.Token);
            if (!ReadyToSend())
            {
                return;
            }
            if (!services.AiCredentials.HasApiKey(settings.BaseUrl))
            {
                await RefreshAiConfigurationAsync();
                return;
            }
            conversation = AiConversations.Active ?? await AiConversations.CreateAsync(project, generation, cancellation.Token);
            if (!Current())
            {
                return;
            }
            if (AiConversations.Active is null)
            {
                SetActiveAiConversation(conversation, creating: true);
                RefreshAiConversationPicker();
            }
            ready = ReadyToSend();
            if (!ready)
            {
                return;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (Current())
            {
                AiStatus.Text = "已停止发送，草稿已保留。";
            }
            return;
        }
        catch (Exception ex)
        {
            if (Current())
            {
                AiStatus.Text = "无法开始 AI 请求：" + ex.Message;
            }
            return;
        }
        finally
        {
            if (ReferenceEquals(aiCancellation, cancellation))
            {
                aiConversationOperationBusy = false;
                if (!ready)
                {
                    EndAiRequest();
                }
            }
        }

        var steering = new AiAgentSteeringQueue();
        steering.MessageDequeued += message =>
        {
            aiAppliedSteering.Enqueue((generation, message));
            _ = Dispatcher.BeginInvoke(DrainAiAppliedSteering);
        };
        aiSteering = steering;
        UpdateAiConversationButtons();
        AiPromptInput.Clear();
        var pendingBubble = AppendAiTranscript("你", prompt);
        StartAiActivity();
        AiStatus.Text = "正在处理…";
        try
        {
            var mcpSession = await GetAiMcpSessionAsync(project, generation, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!Current())
            {
                return;
            }
            agentEditorSession?.BeginTask(prompt);
            var agent = services.CreateAiAgent(settings, mcpSession);
            SetAiActivityStatus("工程工具已就绪，正在请求模型…");
            var sendTask = agent.SendAsync(project, prompt, AiConversations.History, cancellation.Token, AiActivity.Progress,
                steering);
            AiMcpCoordinator.TrackCall(sendTask);
            var reply = await sendTask;
            if (!Current())
            {
                return;
            }
            DrainAiActivityProgress();
            DrainAiAppliedSteering();
            SetAiActivityStatus("正在刷新工程状态并保存对话…");
            var turn = reply.History.LastOrDefault() ?? throw new InvalidOperationException("AI 没有返回本轮对话记录。");
            await aiEditorSyncTask;
            if (!Current())
            {
                return;
            }
            var workspaceNeedsReview = await RefreshAiWorkspaceAfterToolsAsync(project, turn, generation);
            if (!Current())
            {
                return;
            }
            var saved = await AiConversations.SaveReplyAsync(project, generation, conversation, prompt, turn, reply);
            if (!Current())
            {
                return;
            }
            var updated = saved.Conversation;
            var saveError = saved.Error;
            if (saveError is not null)
            {
                Log("AI 对话历史保存失败：" + saveError);
            }
            RefreshAiConversationPicker();
            AiConversationHeading.Text = updated.Title;
            FinishAiActivity();
            AppendAiTranscript("AI", reply.Text, turn);
            UpdateAiContextMeter(settings, reply.Usage?.PromptTokens, hasRequest: true,
                reply.AggregateUsage?.PromptCacheHitTokens,
                reply.AggregateUsage?.PromptCacheMissTokens);
            AiStatus.Text = saveError is not null
                ? "回答已显示，但对话历史保存失败：" + saveError.Message + " 请复制所需内容并新建对话。"
                : "已完成。" + AiCacheStatus(reply.AggregateUsage);
            if (workspaceNeedsReview)
            {
                AiStatus.Text += " 编辑器中有后续未保存的修改，已保留；请核对磁盘文件。";
            }
        }
        catch (Exception ex)
        {
            var cancelled = ex is OperationCanceledException && cancellation.IsCancellationRequested;
            if (!cancelled)
            {
                Log("AI 请求失败：" + ex);
            }
            if (Current())
            {
                DrainAiActivityProgress();
                DrainAiAppliedSteering();
                if (ex is StudioXException { Code: "AI_RESPONSE_FORMAT" } &&
                    ex.Message.StartsWith("模型把工具调用写成了普通文本", StringComparison.Ordinal))
                {
                    ClearAiAnswerPreview();
                }
                await aiEditorSyncTask;
                if (!Current())
                {
                    return;
                }
                if (AiActivity.HasReceivedContent)
                {
                    var reason = cancelled ? "请求已停止" : "请求失败";
                    RetainInterruptedAiActivity($"{reason}；上方保留本轮已收到的内容与工具记录，此轮未存入历史。");
                }
                else
                {
                    FinishAiActivity();
                    AiTranscriptItems.Children.Remove(pendingBubble);
                }
                RestoreAiComposerAfterInterrupted(original, steering);
                AiStatus.Text = cancelled ? "AI 请求已停止，可修改问题后重试。" : "AI 请求失败：" + ex.Message;
                UpdateAiEmptyHint();
            }
        }
        finally
        {
            var unconsumed = steering.DrainPending();
            if (ReferenceEquals(aiCancellation, cancellation))
            {
                if (Current() && unconsumed.Count > 0)
                {
                    RestoreAiPendingSteering(unconsumed);
                }
                EndAiRequest();
                if (Current() && agentEditorSession is { } finishedSession)
                {
                    agentChangesView?.Refresh(finishedSession);
                }
            }
        }
    }

    private void EndAiRequest()
    {
        aiCancellation = null;
        aiSteering = null;
        AiCancelButton.IsEnabled = false;
        AiCancelButton.Visibility = Visibility.Collapsed;
        UpdateAiSteeringBanner();
        UpdateAiConversationButtons();
    }

    private void AiCancel_Click(object sender, RoutedEventArgs e)
    {
        aiCancellation?.Cancel();
        AiCancelButton.IsEnabled = false;
        UpdateAiConversationButtons();
    }

    private void QueueAiSteeringFromComposer()
    {
        var text = AiPromptInput.Text.Trim();
        if (text.Length == 0)
        {
            AiStatus.Text = "请输入要调整的方向。";
            return;
        }
        if (text.Length > 4_000 || text.Contains('\0'))
        {
            AiStatus.Text = "单次提示不能超过 4,000 字符或含有空字符。";
            return;
        }
        if (aiSteering?.TryEnqueue(text) != true)
        {
            AiStatus.Text = "这一轮已经结束；请将提示作为下一条消息发送。";
            return;
        }
        AiPromptInput.Clear();
        UpdateAiSteeringBanner();
        AiStatus.Text = "已排队，当前调用结束后应用。";
    }

    private void AiSteeringRemove_Click(object sender, RoutedEventArgs e)
    {
        if (aiSteering is null)
        {
            return;
        }
        var removed = aiSteering.ClearPending();
        UpdateAiSteeringBanner();
        if (removed.Count > 0)
        {
            RestoreAiPendingSteering(removed);
            AiStatus.Text = $"已撤回 {removed.Count} 条尚未注入的提示，已放回输入栏。";
        }
    }

    private void UpdateAiSteeringBanner()
    {
        var pending = aiSteering?.PendingMessages;
        if (pending is not { Count: > 0 })
        {
            AiSteeringBanner.Visibility = Visibility.Collapsed;
            return;
        }
        AiSteeringCount.Text = pending.Count == 1
            ? "待注入 · 当前步骤完成后应用"
            : $"待注入 {pending.Count} 条 · 当前步骤完成后应用";
        AiSteeringText.Text = pending[^1];
        AiSteeringBanner.Visibility = Visibility.Visible;
    }

    private void DrainAiAppliedSteering()
    {
        while (aiAppliedSteering.TryDequeue(out var applied))
        {
            if (applied.Generation != aiProjectGeneration)
            {
                continue;
            }
            var row = AppendAiTranscript("你", applied.Message, heading: "调整方向");
            if (AiActivity.Row is not null && AiTranscriptItems.Children.Contains(AiActivity.Row))
            {
                AiTranscriptItems.Children.Remove(row);
                AiTranscriptItems.Children.Insert(AiTranscriptItems.Children.IndexOf(AiActivity.Row), row);
            }
        }
        UpdateAiSteeringBanner();
    }

    private void RestoreAiComposerAfterInterrupted(string original, AiAgentSteeringQueue steering)
    {
        var pending = steering.DrainPending();
        AiPromptInput.Text = string.Join("\n\n", new[] { original }
            .Concat(pending).Append(AiPromptInput.Text).Where(part => part.Length > 0));
        UpdateAiSteeringBanner();
    }

    private void RestoreAiPendingSteering(IReadOnlyList<string> pending)
    {
        AiPromptInput.Text = string.Join("\n\n", pending.Append(AiPromptInput.Text)
            .Where(part => part.Length > 0));
        AiStatus.Text = "本轮已结束；未注入的提示已放回输入栏。";
    }

    private static string AiCacheStatus(AiAgentUsageTotals? usage)
    {
        if (usage?.PromptCacheHitTokens is not { } hit ||
            usage.PromptCacheMissTokens is not { } miss)
        {
            return "";
        }
        var reportedTotal = (decimal)hit + miss;
        if (reportedTotal == 0)
        {
            return "";
        }
        return $" 本轮 API 已报告输入缓存命中 {hit:N0} / {reportedTotal:N0} tokens（{(double)((decimal)hit / reportedTotal):P0}）。";
    }

    private Grid AppendAiTranscript(string role, string content, AiAgentTurn? turn = null,
        string? heading = null)
    {
        var row = AiTranscriptRenderer.CreateBubble(role, content, turn, heading);
        AiTranscriptItems.Children.Add(row);
        UpdateAiEmptyHint();
        AiTranscript.ScrollToEnd();
        return row;
    }

    private void UpdateAiEmptyHint()
    {
        var empty = AiTranscriptItems.Children.Count == 0;
        AiEmptyHint.Visibility = empty && AiTranscript.Visibility == Visibility.Visible && aiApiConfigured ? Visibility.Visible : Visibility.Collapsed;
        AiUnconfiguredHint.Visibility = empty && AiTranscript.Visibility == Visibility.Visible && !aiApiConfigured ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetActiveAiConversation(AiConversation? conversation, bool projectChanged = false, bool creating = false)
    {
        var draft = AiConversations.Select(conversation, AiPromptInput.Text, projectChanged, creating);
        // 撤销栈和草稿一样只属于当前对话，特别是切换工程后不能用 Ctrl+Z 恢复旧输入。
        AiPromptInput.IsUndoEnabled = false;
        AiPromptInput.Text = draft;
        AiPromptInput.IsUndoEnabled = true;
        AiPromptPanel.Visibility = aiApiConfigured || draft.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AiConversationHeading.Text = conversation?.Title ?? "";
        AiConversationHeading.Visibility = conversation is null ? Visibility.Collapsed : Visibility.Visible;
        AiTranscriptItems.Children.Clear();
        if (conversation is not null)
        {
            foreach (var turn in conversation.Turns)
            {
                AppendAiTranscript("你", turn.User);
                foreach (var steering in turn.SteeringMessages ?? [])
                {
                    AppendAiTranscript("你", steering, heading: "调整方向");
                }
                AppendAiTranscript("AI", turn.Assistant, turn);
            }
        }
        UpdateAiEmptyHint();
        if (aiDisplaySettings is { } settings)
        {
            UpdateAiContextMeter(settings, conversation?.LastPromptTokens,
            conversation is { Turns.Count: > 0 },
            conversation?.LastPromptCacheHitTokens,
            conversation?.LastPromptCacheMissTokens);
        }
        UpdateAiConversationButtons();
    }

    private void RefreshAiConversationPicker()
    {
        aiConversationPickerUpdating = true;
        AiConversationPicker.ItemsSource = null;
        AiConversationPicker.ItemsSource = AiConversations.Conversations;
        AiConversationPicker.SelectedItem = AiConversations.Conversations.FirstOrDefault(item => item.Id == AiConversations.Active?.Id);
        aiConversationPickerUpdating = false;
        AiHistoryCount.Text = $"{AiConversations.Conversations.Count} 条";
        AiHistoryEmptyHint.Visibility = AiConversations.Conversations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateAiConversationButtons();
    }

    private void UpdateAiConversationButtons()
    {
        RefreshPluginCommandState();
        var available = projectDirectory is not null && !aiConversationLoading &&
            !aiConversationOperationBusy && aiCancellation is null;
        AiHistoryButton.IsEnabled = available;
        AiConversationPicker.IsEnabled = available && AiConversations.Conversations.Count > 0;
        AiNewConversationButton.IsEnabled = available;
        AiDeleteConversationButton.IsEnabled = available && AiConversations.Active is not null;
        AiModelButton.IsEnabled = aiApiConfigured && AiPromptPanel.Visibility == Visibility.Visible &&
            !aiConversationOperationBusy && aiCancellation is null;
        AiModelButtonText.MaxWidth = aiCancellation is null ? 165 : 115;
        AiThinkingSlider.IsEnabled = aiApiConfigured && aiCancellation is null &&
            aiDisplaySettings is { } settings && AiSettingsService.SupportsReasoningEffort(settings);
        var adjusting = aiCancellation is { IsCancellationRequested: false } && aiSteering?.IsAccepting == true;
        AiSendButton.IsEnabled = aiApiConfigured && AiPromptPanel.Visibility == Visibility.Visible &&
            (adjusting || available && !AiConversations.SaveFailed);
        AiComposerHint.Text = !aiApiConfigured ? "仅编辑草稿 · 左 Shift+Enter 换行"
            : adjusting ? "Enter 调整方向 · 左 Shift+Enter 换行" : "Enter 发送 · 左 Shift+Enter 换行";
        AiSendButton.ToolTip = !aiApiConfigured ? "配置 API Key 后才能发送" :
            adjusting ? "调整方向：中断模型生成后应用；已开始的工具完成后应用" : "发送";
        System.Windows.Automation.AutomationProperties.SetName(AiSendButton,
            adjusting ? "运行中调整方向" : "发送 AI 消息");
        AiPromptInput.ToolTip = !aiApiConfigured ? "可先编辑草稿，配置 API Key 后再发送。" : adjusting
            ? "Enter 调整方向，中断模型生成后应用；已开始的工具完成后应用。左 Shift+Enter 换行。"
            : "Enter 发送；左 Shift+Enter 换行。可读取未保存代码，操作按当前授权模式执行。";
    }

    private async Task LoadAiConversationsForProjectAsync(string project, int generation)
    {
        try
        {
            await LoadAgentAccessAsync(project, generation);
            if (!await AiConversations.LoadAsync(project, generation))
            {
                return;
            }
            var conversations = AiConversations.Conversations;
            // 读取历史期间输入的新问题仍属于新对话，不应自动接在上次会话后。
            if (AiPromptInput.Text.Length == 0)
            {
                SetActiveAiConversation(conversations.FirstOrDefault());
            }
            RefreshAiConversationPicker();
            AiStatus.Text = conversations.Count == 0
                ? "当前工程尚无 AI 对话，可直接提问或新建对话。"
                : $"已恢复当前工程的 {conversations.Count} 条对话。模型仅接收最近的对话轮次。";
        }
        catch (Exception ex)
        {
            if (generation == aiProjectGeneration)
            {
                AiStatus.Text = "读取工程 AI 历史失败：" + ex.Message;
            }
        }
        finally
        {
            if (generation == aiProjectGeneration)
            {
                aiConversationLoading = false;
                UpdateAiConversationButtons();
            }
        }
    }

    private void AiConversationPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (aiConversationPickerUpdating || aiCancellation is not null || aiConversationOperationBusy || aiConversationLoading ||
            AiConversationPicker.SelectedItem is not AiConversation conversation ||
            conversation.Id == AiConversations.Active?.Id)
        {
            return;
        }
        AiHistoryPopup.IsOpen = false;
        SetActiveAiConversation(conversation);
        AiStatus.Text = AiConversations.SaveFailed
            ? "这条对话的回答未能保存。请复制所需内容并新建对话。"
            : $"已切换到“{conversation.Title}”。";
    }

    private async void AiNewConversation_Click(object sender, RoutedEventArgs e)
    {
        if (projectDirectory is not { } project || aiCancellation is not null ||
            aiConversationLoading || aiConversationOperationBusy)
        {
            return;
        }
        CloseAiPopups();
        if (AiConversations.Active is { Turns.Count: 0 } && !AiConversations.HasUnboundDraft)
        {
            AiStatus.Text = "已经是新对话，可以直接提问。";
            AiPromptInput.Focus();
            return;
        }
        var generation = aiProjectGeneration;
        aiConversationOperationBusy = true;
        UpdateAiConversationButtons();
        try
        {
            var conversation = await AiConversations.CreateAsync(project, generation);
            if (generation != aiProjectGeneration ||
                !string.Equals(projectDirectory, project, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            SetActiveAiConversation(conversation, creating: true);
            RefreshAiConversationPicker();
            AiStatus.Text = "已新建对话。原有历史仍可从列表打开。";
            AiPromptInput.Focus();
        }
        catch (Exception ex)
        {
            if (generation == aiProjectGeneration)
            {
                AiStatus.Text = "新建对话失败：" + ex.Message;
            }
        }
        finally
        {
            if (generation == aiProjectGeneration)
            {
                aiConversationOperationBusy = false;
                UpdateAiConversationButtons();
            }
        }
    }

    private async void AiDeleteConversation_Click(object sender, RoutedEventArgs e)
    {
        if (projectDirectory is not { } project || AiConversations.Active is not { } selected ||
            aiCancellation is not null || aiConversationLoading || aiConversationOperationBusy)
        {
            return;
        }
        var generation = aiProjectGeneration;
        var draftWarning = AiPromptInput.Text.Length > 0 ? "未发送的草稿也会删除。" : "";
        if (MessageBox.Show(this, $"删除当前工程中的“{selected.Title}”？{draftWarning}此操作无法撤销。",
                "删除 AI 对话", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }
        if (!IsCurrentAiEditorProject(project, generation) || AiConversations.Active?.Id != selected.Id)
        {
            return;
        }
        aiConversationOperationBusy = true;
        AiPromptInput.IsReadOnly = true;
        UpdateAiConversationButtons();
        try
        {
            await AiConversations.DeleteAsync(project, generation, selected);
            if (generation != aiProjectGeneration ||
                !string.Equals(projectDirectory, project, StringComparison.OrdinalIgnoreCase) ||
                AiConversations.Active?.Id != selected.Id)
            {
                return;
            }
            SetActiveAiConversation(AiConversations.Conversations.FirstOrDefault());
            RefreshAiConversationPicker();
            AiHistoryPopup.IsOpen = false;
            AiStatus.Text = "已删除所选对话。";
        }
        catch (Exception ex)
        {
            if (generation == aiProjectGeneration)
            {
                AiStatus.Text = "删除对话失败：" + ex.Message;
            }
        }
        finally
        {
            if (generation == aiProjectGeneration)
            {
                AiPromptInput.IsReadOnly = false;
                aiConversationOperationBusy = false;
                UpdateAiConversationButtons();
            }
        }
    }

    private void AiThinkingSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateAiThinkingLabel();
        if (aiThinkingSliderUpdating || !IsLoaded || aiDisplaySettings is null ||
            !AiSettingsService.SupportsReasoningEffort(aiDisplaySettings))
        {
            return;
        }
        var effort = ((int)Math.Round(AiThinkingSlider.Value)) switch
        {
            0 => "none",
            1 => "low",
            3 => "max",
            _ => "high"
        };
        var previous = aiThinkingSaveTask;
        var generation = ++aiThinkingSaveGeneration;
        aiThinkingSaveTask = SaveAiThinkingEffortAsync(previous, effort, generation);
    }

    private async Task SaveAiThinkingEffortAsync(Task previous, string effort, int generation)
    {
        try
        {
            await previous;
            if (generation != aiThinkingSaveGeneration)
            {
                return;
            }
            var settings = await services.AiSettings.LoadAsync();
            if (!AiSettingsService.SupportsReasoningEffort(settings))
            {
                return;
            }
            await services.AiSettings.SaveAsync(settings with
            {
                ReasoningEffort = effort
            });
            aiDisplaySettings = settings with
            {
                ReasoningEffort = effort
            };
        }
        catch (Exception ex)
        {
            AiStatus.Text = "保存思考强度失败：" + ex.Message;
            await RefreshAiConfigurationAsync();
        }
    }

    private void UpdateAiThinkingLabel()
    {
        if (AiThinkingSlider is null || AiThinkingValue is null)
        {
            return;
        }
        var intensity = ((int)Math.Round(AiThinkingSlider.Value)) switch
        {
            0 => "关闭",
            1 => "低",
            3 => "最大",
            _ => "高"
        };
        AiThinkingValue.Text = intensity;
        if (AiModelButtonText is null)
        {
            return;
        }
        var model = aiDisplaySettings?.Model ?? "模型";
        var supported = aiDisplaySettings is { } settings && AiSettingsService.SupportsReasoningEffort(settings);
        AiModelButtonText.Text = supported ? $"{model} · {intensity}" : model;
        AiModelButton.ToolTip = supported ? $"{model} · {intensity}；点击调整思考强度" : model;
    }

    private AiUsageMeterPresenter? aiUsageMeterPresenter;

    private void UpdateAiContextMeter(AiSettings settings, int? promptTokens, bool hasRequest,
        long? cacheHitTokens = null, long? cacheMissTokens = null)
    {
        aiUsageMeterPresenter ??= new(AiContextArc, AiContextFull, AiContextBadge, AiCacheUsageText);
        aiUsageMeterPresenter.Update(settings, promptTokens, hasRequest, cacheHitTokens, cacheMissTokens);
    }

    private void ResetAiForProjectChange()
    {
        CloseAiPopups();
        aiCancellation?.Cancel();
        aiConversationOperationBusy = false;
        AiPromptInput.IsReadOnly = false;
        EndAiRequest();
        // 此时工程路径已经切换，旧工具的完成事件不能再按当前路径触发编辑器同步。
        aiActivityPresenter?.Finish(discardProgress: true);
        QueueAiMcpSessionDisposal();
        var generation = AiConversations.BindProject(projectDirectory);
        aiConversationLoading = projectDirectory is not null;
        SetActiveAiConversation(null, projectChanged: true);
        RefreshAiConversationPicker();
        AiStatus.Text = projectDirectory is null
            ? "请先打开工程"
            : "正在读取当前工程的 AI 对话历史…";
        if (projectDirectory is { } project)
        {
            _ = LoadAiConversationsForProjectAsync(project, generation);
        }
    }
}
