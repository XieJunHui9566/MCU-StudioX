namespace StudioX.Desktop;

using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Application.Mcp;

public partial class MainWindow
{
    internal async Task RenderAgentEntryPreviewAsync(string directory)
    {
        const string sensitive = "PRIVATE_FIXTURE";
        var checks = new List<string>();
        void Check(bool passed, string name)
        {
            if (!passed)
            {
                throw new InvalidOperationException(name);
            }
            checks.Add(name);
        }
        static void Click(FrameworkElement item) => item.RaiseEvent(new RoutedEventArgs(
            item is MenuItem ? MenuItem.ClickEvent : Button.ClickEvent));
        async Task Layout()
        {
            UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ContextIdle);
        }
        diagnosticPoll.Stop();
        Width = 1440;
        Height = 900;
        // 直接提供未配置的显示状态，不读取系统凭据，不启动模型、MCP、串口或工程工具。
        RevealAiSidebar();
        ApplyAiConfiguration(new AiSettings(), false);
        var build = BuildLog.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "AI 诊断构建"));
        Click(build);
        Check(AiPromptInput.Text.Length == 0, "未打开工程时不创建草稿");
        projectDirectory = directory;
        try
        {
            BuildLog.Text = sensitive;
            const string source = "int main(void) { return 0; }";
            const string path = "src/main.c";
            ShowSource(new SourceDocument(path, source, Encoding.UTF8, "preview", false));
            diagnosticDebounce.Stop();
            buildDiagnostics[path] = (source,
                [new(path, 1, 5, false, "undefined reference " + sensitive), new(path, 1, 11, true, "unused " + sensitive)], "构建");
            RefreshDiagnosticMarkers();
            ShowBottom(4);
            await Layout();
            AiPromptInput.Text = "已有提问";
            AiPromptInput.SelectAll();
            Click(build);
            var first = AiPromptInput.Text;
            Check(first.StartsWith("已有提问", StringComparison.Ordinal) && first.Contains(path) &&
                first.Contains("链接时未定义引用") && first.Contains("hardware_context()") && !first.Contains(sensitive),
                "构建诊断保留原输入，仅使用相对位置和分类");
            Check(AiPromptPanel.IsVisible && !AiSendButton.IsEnabled && !AiPromptInput.IsReadOnly, "无 API Key 可编辑草稿，发送保持禁用");
            ApplyAiConfiguration(new AiSettings(), true);
            Check(AiSendButton.IsEnabled && AiPromptInput.Text == first && AiComposerHint.Text.Contains("Enter 发送"),
                "切换为可用状态保留输入，仍需手动发送");
            ApplyAiConfiguration(new AiSettings(), false);
            Check(!AiSendButton.IsEnabled && AiPromptPanel.IsVisible && AiComposerHint.Text.Contains("仅编辑草稿"),
                "凭据不可用时保留草稿并切换按键说明");
            Click(build);
            Check(AiPromptInput.Text == first, "连续点击不重复追加");
            aiConversationOperationBusy = true;
            AiPromptInput.Text = "会话切换中";
            Click(build);
            aiConversationOperationBusy = false;
            Check(AiPromptInput.Text == "会话切换中", "会话切换时不向其它对话追加草稿");
            AiPromptInput.Text = new string('x', 3999);
            Click(build);
            Check(AiPromptInput.Text.Length == 3999 && AiStatus.Text.Contains("4,000"), "超长时不截断原输入");
            AiPromptInput.Clear();
            ProblemsGrid.SelectedItem = problemRows[0];
            var problem = ProblemsGrid.ContextMenu.Items.OfType<MenuItem>().Single();
            var row = (DataGridRow)ProblemsGrid.ItemContainerGenerator.ContainerFromItem(problemRows[1]);
            Check(TargetProblem(problem, false, row), "问题菜单可定位右击行");
            Click(problem);
            Check(AiPromptInput.Text.Contains("第 11 列") && AiPromptInput.Text.Contains("警告") &&
                !AiPromptInput.Text.Contains(sensitive), "右击行优先于当前选中行，不复制诊断原文");
            Check(!ProblemQuestion(new(@"C:\private\PRIVATE_FIXTURE.c", 1, 1, false, sensitive)).Contains(sensitive),
                "绝对路径和原始消息不进入草稿");
            Check(TargetProblem(problem, true, null), "键盘打开问题菜单使用当前选中行");
            ClearBuildDiagnostics();
            AiPromptInput.Clear();
            Click(problem);
            Check(AiPromptInput.Text.Length == 0, "菜单打开后已失效的问题不会进入草稿");
            var bench = SourceEditor.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "AI 生成 Testbench 并验证"));
            void OpenSourceMenu() => SourceEditor.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            OpenSourceMenu();
            Check(bench.Visibility == Visibility.Collapsed, "普通 C 文件不显示 RTL 入口");
            ShowSource(new SourceDocument("logic/计数器.v", "module counter; // " + sensitive + "\nendmodule", Encoding.UTF8, "preview", false));
            diagnosticDebounce.Stop();
            OpenSourceMenu();
            Click(bench);
            Check(bench.Visibility == Visibility.Visible && AiPromptInput.Text.Contains("logic/计数器.v") &&
                AiPromptInput.Text.Contains("ag32_logic_workflow_settings()") && AiPromptInput.Text.Contains("未验证") &&
                AiPromptInput.Text.Contains("project_verify(simulate=true)") && !AiPromptInput.Text.Contains(sensitive),
                "RTL 入口使用相对文件名并明确要求仿真，不复制源码");
            await Layout();
            Render(this, Path.Combine(directory, "rtl.png"));
            AiPromptInput.Clear();
            var board = new Ag32InterconnectView(InterconnectSample(), (_, _) => throw new InvalidOperationException("不应写入"))
            {
                IpLibrary = services.Ag32PinPlanning.IpLibrary
            };
            ShowInterconnectDocument(board);
            Click(board.ExplainAi);
            Check(AiPromptInput.Text.Contains("ag32_interconnect_read") && AiPromptInput.Text.Contains("C 调用示例"), "GPIO 连线入口请求真实接口说明");
            AiPromptInput.Clear();
            board.IpTab.IsSelected = true;
            await Layout();
            var ip = (Ag32SoftIpView)board.IpTab.Content;
            Click(ip.ExplainAi);
            Check(AiPromptInput.Text.Contains("寄存器表"), "轻量 IP 入口使用同一套寄存器说明");
            foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light, ThemeService.Dark with
            {
                Id = "custom", Colors = new(ThemeService.Dark.Colors) { ["Accent"] = "#F4C95D", ["OnAccent"] = "#201C13" }
            } })
            {
                ApplyTheme(theme);
                if (theme.Id == "custom")
                {
                    Resources["WorkbenchFontSize"] = 18.0;
                }
                await Layout();
                Check(ip.ExplainAi.IsVisible && AiPromptInput.IsVisible && AiPromptInput.ActualWidth > 100,
                    theme.Id + " 画布入口和草稿可见");
                Render(this, Path.Combine(directory, "ip-" + theme.Id + ".png"));
            }
            Click(ip.ShowPalette);
            Click(ip.Palette.Children.OfType<Button>().First());
            AiPromptInput.Clear();
            Click(ip.ExplainAi);
            Check(board.HasDraft && AiPromptInput.Text.Length == 0, "未应用的设计不会被解释为已保存的版本");
            var summary = SerialQuestion(new(false, sensitive, 12, 7, 3, 2, null, [sensitive]));
            Check(summary.Contains("12 字节") && summary.Contains("丢帧 3") && !summary.Contains(sensitive),
                "串口只保留数字统计，不包含端口消息或错误原文");
            Click(SerialView.AiStatistics);
            Check(AiPromptInput.Text.Contains("串口统计"), "串口统计按钮只创建草稿");
            Check(aiCancellation is null && aiMcpCoordinator is null && AiConversations.Active is null &&
                AiTranscriptItems.Children.Count == 0, "未创建对话、提交请求或启动工具");
            await CheckAgentConversationSafetyAsync(directory, Check);
            await File.WriteAllTextAsync(Path.Combine(directory, "result.json"), JsonSerializer.Serialize(new
            {
                passed = true,
                checks,
                hardware = false,
                api = false
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            AiPromptInput.Clear();
            ClearAg32Documents();
            projectDirectory = null;
        }
    }

    private async Task CheckAgentConversationSafetyAsync(string directory, Action<bool, string> check)
    {
        // 预览使用空白的专属历史目录。屏障让“发送”停在读取配置之前，绝不进入模型或工程工具调用。
        aiConversationController = new(new AiConversationStore(Path.Combine(directory, "history")));
        var generation = AiConversations.BindProject(directory);
        ApplyAiConfiguration(new AiSettings(), true);
        var timeout = TimeSpan.FromSeconds(5);
        TaskCompletionSource PausePreparation()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            aiThinkingSaveTask = gate.Task;
            return gate;
        }
        var gate = PausePreparation();
        AiPromptInput.Text = "原提问";
        var sending = SendAiMessageAsync();
        check(!AiSendButton.IsEnabled && AiCancelButton.IsEnabled, "等待设置时允许停止，不可重复发送");
        const string draft = "  新输入，保留空白  ";
        AiPromptInput.Text = draft;
        gate.SetResult();
        await sending.WaitAsync(timeout);
        check(AiPromptInput.Text == draft && AiStatus.Text.Contains("本次未发送") &&
              aiMcpCoordinator is null && AiConversations.Active is null, "准备期间修改问题，不发送旧快照或清空新输入");
        gate = PausePreparation();
        sending = SendAiMessageAsync();
        AiCancel_Click(AiCancelButton, new RoutedEventArgs());
        await sending.WaitAsync(timeout);
        gate.SetResult();
        check(AiPromptInput.Text == draft && AiSendButton.IsEnabled && aiCancellation is null &&
              !aiConversationOperationBusy && aiMcpCoordinator is null, "停止准备无需等待设置保存，保留原草稿");
        await PrepareAiDraftAsync("失效来源", () => false);
        check(AiPromptInput.Text == draft, "侧栏准备期间诊断或编辑器已变化时不追加旧问题");

        var first = await AiConversations.CreateAsync(directory, generation);
        SetActiveAiConversation(first, creating: true);
        check(AiPromptInput.Text == draft && !AiConversations.HasUnboundDraft, "首次新建对话接住尚未绑定历史的输入");
        SetActiveAiConversation(null);
        AiPromptInput.Text = "从新对话切入历史的草稿";
        SetActiveAiConversation(first);
        var second = await AiConversations.CreateAsync(directory, generation);
        SetActiveAiConversation(second, creating: true);
        check(AiPromptInput.Text == "从新对话切入历史的草稿" && !AiPromptInput.CanUndo,
            "查看历史后新建仍能取回原草稿，撤销栈不跨会话");
        SetActiveAiConversation(first);
        check(AiPromptInput.Text == draft, "每条历史完整保留自己的草稿");

        // 构造创建时间冲突，真实存储应拒绝覆盖，切换后内存答复也应受保护。
        var turn = new AiAgentTurn("未能保存的问题", "仅在内存中的回答");
        var failed = await AiConversations.SaveReplyAsync(directory, generation,
            first with
            {
                CreatedUtc = first.CreatedUtc.AddMinutes(-1)
            }, turn.User, turn, new AiAgentReply(turn.Assistant, [turn]));
        RefreshAiConversationPicker();
        AiConversationPicker.SelectedItem = second;
        check(failed.Error is not null && AiSendButton.IsEnabled && AiPromptInput.Text == "从新对话切入历史的草稿",
            "单条对话保存失败不阻塞其他对话");
        AiConversationPicker.SelectedItem = AiConversations.Conversations.Single(item => item.Id == first.Id);
        check(AiConversations.History.Single() == turn && AiConversations.SaveFailed && !AiSendButton.IsEnabled &&
              AiPromptInput.Text == draft, "返回保存失败的对话仍可复制回答，并继续禁止覆盖");
        AiConversationPicker.SelectedItem = second;
        AiPromptInput.Text = draft;
        aiSteering = new();
        aiSteering.TryEnqueue("方向一");
        aiSteering.TryEnqueue("方向二");
        AiSteeringRemove_Click(this, new RoutedEventArgs());
        check(aiSteering.PendingCount == 0 && AiPromptInput.Text.StartsWith("方向一") &&
              AiPromptInput.Text.Contains("方向二") && AiPromptInput.Text.EndsWith(draft), "撤回提示放回输入栏，保留已有输入和前后空白");
        aiSteering = null;

        var request = new StudioXMcpApprovalRequest(directory, "project_edit_file", "离线授权卡测试", StudioXMcpPermission.FileWrite);
        var count = AiTranscriptItems.Children.Count;
        using var stopping = new CancellationTokenSource();
        aiCancellation = stopping;
        var approve = RequestAiMcpApprovalAsync(request, generation, CancellationToken.None);
        check(AiTranscriptItems.Children.Count == count + 1, "逐次审批等待明确选择");
        AiCancel_Click(AiCancelButton, new RoutedEventArgs());
        check(!await approve.WaitAsync(timeout) && AiTranscriptItems.Children.Count == count, "停止对话撤下授权卡，即使工具令牌未取消");
        EndAiRequest();
        approve = RequestAiMcpApprovalAsync(request with
        {
            Summary = new string('x', 1_601)
        }, generation, CancellationToken.None);
        var card = (Border)AiTranscriptItems.Children[^1];
        var actions = (StackPanel)((StackPanel)card.Child).Children[^1];
        var allow = actions.Children.OfType<Button>().Last();
        allow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(!allow.IsEnabled && !await approve.WaitAsync(timeout), "截断详情即使收到允许事件也不会授权");

        approve = RequestAiMcpApprovalAsync(request, generation, CancellationToken.None);
        gate = PausePreparation();
        sending = SendAiMessageAsync();
        var completions = 0;
        aiActivityPresenter = new(AiTranscriptItems, AiTranscript, UpdateAiEmptyHint, _ => completions++);
        var progress = new AiAgentProgress(AiAgentProgressKind.ToolCallCompleted, 1, "src/main.c", ToolName: "project_edit_file");
        StartAiActivity();
        AiActivity.Progress!.Report(progress);
        FinishAiActivity();
        check(completions == 1, "同工程正常结束仍处理已完成工具的编辑器同步通知");
        StartAiActivity();
        var retired = AiActivity.Progress!;
        retired.Report(progress);
        projectDirectory = null;
        ResetAiForProjectChange();
        retired.Report(progress);
        DrainAiActivityProgress();
        check(completions == 1 && AiActivity.Progress is null, "切换工程丢弃旧任务积压和迟到的同步通知");
        AiPromptInput.Text = "切换后的新输入";
        var status = AiStatus.Text;
        gate.SetResult();
        await sending.WaitAsync(timeout);
        check(!await approve.WaitAsync(timeout) && AiTranscriptItems.Children.Count == 0 &&
              AiPromptInput.Text == "切换后的新输入" && AiStatus.Text == status && aiMcpCoordinator is null,
            "切换工程拒绝待审批操作，过期准备任务不回填文字、状态或启动会话");
    }
}
