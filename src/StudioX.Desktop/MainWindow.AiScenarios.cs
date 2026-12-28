namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Application;
using StudioX.Application.Serial;

public partial class MainWindow
{
    private void InitializeAiScenarios()
    {
        var build = new MenuItem
        {
            Header = "AI 诊断构建",
            ToolTip = "按首条结构化错误起草提问，发送前可编辑。不会附带构建输出。"
        };
        build.Click += async (_, _) =>
        {
            var question = BuildQuestion();
            await PrepareAiDraftAsync(question, () => question == BuildQuestion());
        };
        BuildLog.ContextMenu.Items.Add(new Separator());
        BuildLog.ContextMenu.Items.Add(build);

        var problem = new MenuItem { Header = "AI 解释此问题", ToolTip = "仅使用相对位置、级别与问题类别起草提问。" };
        var problems = new ContextMenu();
        SetMenuColors(problems);
        problems.Items.Add(problem);
        ProblemsGrid.ContextMenu = problems;
        ProblemsGrid.ContextMenuOpening += (_, e) =>
        {
            if (!TargetProblem(problem, e.CursorLeft < 0, e.OriginalSource as DependencyObject))
            {
                e.Handled = true;
            }
        };
        problem.Click += async (_, _) =>
        {
            if (problem.Tag is not WeakReference<EditorProblemRow> target || !target.TryGetTarget(out var row) || !ProblemsGrid.Items.Contains(row))
            {
                Status.Text = "问题列表已更新，请重新选择诊断。";
                return;
            }
            await PrepareAiDraftAsync(ProblemQuestion(row.Diagnostic), () => ProblemsGrid.Items.Contains(row));
        };

        var bench = new MenuItem
        {
            Header = "AI 生成 Testbench 并验证",
            Visibility = Visibility.Collapsed,
            ToolTip = "按当前 Verilog 文件起草测试任务。AG32 工程可请求编译与 RTL 仿真，发送前可编辑。"
        };
        bench.Click += async (_, _) =>
        {
            if (activeEditor is not { } editor || !IsActiveSourceTab || !IsVerilogDocument)
            {
                return;
            }
            var file = DraftLocation(editor.Source.RelativePath);
            var version = editor.Buffer.Version;
            var line = SourceEditor.TextArea.Caret.Line;
            await PrepareAiDraftAsync($"请为 Verilog 文件{file}第 {line} 行附近的模块生成自检 Testbench，覆盖正常、边界和超时场景。先核对端口、时钟和复位，保留现有测试。"
                + "若工程不支持 AG32 RTL 仿真，只给示例并注明未验证。若支持，用 ag32_logic_workflow_settings() 读取配置，按授权完成修改，确认测试文件和顶层指向本次用例后再调用 project_verify(simulate=true)。"
                + "分别报告编译、仿真和断言结果，列出未验证项。不要下载或操作硬件。",
                () => IsActiveSourceTab && activeEditor == editor && editor.Buffer.Version == version);
        };
        SourceEditor.ContextMenu.Items.Insert(0, bench);
        SourceEditor.ContextMenu.Opened += (_, _) =>
            bench.Visibility = IsActiveSourceTab && IsVerilogDocument ? Visibility.Visible : Visibility.Collapsed;
        SerialView.AiStatistics.Click += async (_, _) => await PrepareAiDraftAsync(SerialQuestion(services.Serial.Status));
    }

    private bool TargetProblem(MenuItem item, bool keyboard, DependencyObject? source)
    {
        // 菜单关闭可能早于 Click。记录右击行，避免读到此前的选中行或长期保留源码快照。
        var row = keyboard ? ProblemsGrid.SelectedItem as EditorProblemRow
            : source != null && ItemsControl.ContainerFromElement(ProblemsGrid, source) is DataGridRow { Item: EditorProblemRow hit }
                ? hit : null;
        item.Tag = row is null ? null : new WeakReference<EditorProblemRow>(row);
        return row is not null;
    }

    private string BuildQuestion()
    {
        var diagnostics = buildDiagnostics.Values.SelectMany(batch => batch.Items);
        var first = diagnostics.FirstOrDefault(item => !item.IsWarning) ?? diagnostics.FirstOrDefault();
        return first is not null ? ProblemQuestion(first)
            : "请用 hardware_context() 核对当前工程的器件和工具链，分析构建失败的原因。当前没有可定位的结构化诊断，"
                + "请先说明需要我提供的最少脱敏信息或复现步骤，不要猜测错误原文。先给排查建议，不修改工程或操作硬件。";
    }

    private static string ProblemQuestion(BuildDiagnostic diagnostic)
    {
        // 工具原文可能包含命令行、密钥或无关指令。只提取固定分类和可审阅的相对位置。
        var message = diagnostic.Message;
        bool Has(string value) => message.Contains(value, StringComparison.OrdinalIgnoreCase);
        var category = Has("undeclared") ? "标识符未声明"
            : Has("undefined reference") ? "链接时未定义引用"
            : Has("file not found") || Has("no such file") ? "缺少文件"
            : Has("redefinition") || Has("multiple definition") ? "重复定义"
            : Has("unused") ? "未使用的声明"
            : Has("syntax error") ? "语法错误" : "";
        var where = DraftLocation(diagnostic.RelativePath)
            + (diagnostic.Line > 0 ? $"第 {diagnostic.Line} 行" : "")
            + (diagnostic.Column > 0 ? $"第 {diagnostic.Column} 列" : "");
        return $"请分析{where}的{(diagnostic.IsWarning ? "警告" : "错误")}{(category.Length > 0 ? $"（{category}）" : "")}。"
            + "用 hardware_context() 核对目标和工具链，结合附近源码分析原因，给出最小修复建议和验证步骤。"
            + "诊断原文未附带，证据不足时请向我询问。先不要修改文件、下载或操作硬件。";
    }

    private static string DraftLocation(string path)
    {
        var relative = path.Replace('\\', '/');
        return relative.Length is > 0 and <= 180 && !Path.IsPathRooted(relative) && !relative.Split('/').Contains("..") &&
            relative.All(c => char.IsLetterOrDigit(c) || c is '/' or '.' or '_' or '-' or ' ')
            ? $" `{relative}` " : "（请补充工程相对路径）";
    }

    private static string SerialQuestion(SerialStatus status) =>
        $"请只根据这份串口统计给出排查建议。接收 {status.Received} 字节，发送 {status.Sent} 字节，丢帧 {status.DroppedFrames}，历史淘汰 {status.DiscardedHistoryBytes} 字节。"
        + "区分显示缓存淘汰和实际丢帧。请勿调用工具、连接设备、读取串口或发送数据。";

    private Task ExplainInterconnectAsync(Ag32InterconnectView editor)
    {
        if (editor != InterconnectDocument || editor.Busy || editor.HasDraft)
        {
            editor.ShowApplyError("AI 只能解释已应用的接口。请先完成当前操作并应用连线，或还原草稿。");
            return Task.CompletedTask;
        }
        return PrepareAiDraftAsync("请用 hardware_context() 和 ag32_interconnect_read 读取当前工程已应用的设计、GPIO 连线和寄存器表。"
            + "从 MCU 收发数据的角度解释每条路径、信号方向、地址与读写权限，核对生成的 C 头文件，给出最小 C 调用示例。"
            + "未定义的地址或接口请标明，不要猜测。只读说明，不修改工程或操作硬件。",
            () => editor == InterconnectDocument && !editor.Busy && !editor.HasDraft);
    }

    private async Task PrepareAiDraftAsync(string question, Func<bool>? stillCurrent = null)
    {
        if (projectDirectory is not { } project)
        {
            Status.Text = "请先打开工程，再准备 AI 提问。";
            return;
        }
        bool Busy() => aiCancellation is not null || aiConversationLoading || aiConversationOperationBusy;
        if (Busy())
        {
            Status.Text = "当前 AI 任务或会话正在处理，请稍后再准备提问。";
            return;
        }
        var generation = aiProjectGeneration;
        var conversation = AiConversations.Active?.Id;
        if (AiSidebar.Visibility != Visibility.Visible)
        {
            await ShowAiSidebarAsync();
        }
        if (closing || closed || projectDirectory != project || generation != aiProjectGeneration || conversation != AiConversations.Active?.Id ||
            Busy() || AiSidebar.Visibility != Visibility.Visible || aiDisplaySettings is null)
        {
            return;
        }
        if (stillCurrent?.Invoke() == false)
        {
            AiStatus.Text = "提问来源已变化，请重新选择。原输入已保留。";
            return;
        }
        if (AiConversations.SaveFailed)
        {
            AiStatus.Text = "本对话有未保存的回答，请复制所需内容并新建对话后重试。";
            return;
        }

        var previous = AiPromptInput.Text;
        if (!previous.EndsWith(question, StringComparison.Ordinal))
        {
            var addition = previous.Length == 0 ? question : Environment.NewLine + Environment.NewLine + question;
            if (previous.Length + addition.Length > 4000)
            {
                AiStatus.Text = "追加后将超过 4,000 字符。原草稿已保留，请先缩短内容。";
                return;
            }
            AiPromptInput.AppendText(addition);
        }
        AiPromptPanel.Visibility = Visibility.Visible;
        UpdateAiConversationButtons();
        AiStatus.Text = !aiApiConfigured ? "草稿未发送。可先编辑，配置 API Key 后再发送。"
            : previous.Length == 0 ? "草稿未发送，请审阅后发送。" : "原输入已保留，请核对完整草稿后发送。";
        AiPromptInput.CaretIndex = AiPromptInput.Text.Length;
        AiPromptInput.Focus();
        AiPromptInput.ScrollToEnd();
    }
}
