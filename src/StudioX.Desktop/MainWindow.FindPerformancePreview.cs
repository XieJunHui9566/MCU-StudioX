namespace StudioX.Desktop;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Document;
using StudioX.Application;
using StudioX.Foundation;

public partial class MainWindow
{
    public async Task RenderFindPerformancePreviewAsync(string directory)
    {
        var checks = new List<string>();
        void Check(bool value, string message)
        {
            if (!value)
            {
                throw new InvalidOperationException(message);
            }
            checks.Add(message);
        }
        const string sample = "// 中文 😀\r\nvalue 12\r\nvalue 34\r\n";
        ShowSource(new SourceDocument("src/find_preview.txt", sample, Encoding.UTF8, "preview", false));
        ShowFindReplace(true);
        FindText.Text = "value";
        Check(FindStatus.Text.Contains("正在查找", StringComparison.Ordinal), "输入事件仅排队，不同步扫描文本");
        await UpdateFindStatusAsync();
        Check(FindStatus.Text.Contains("2 处", StringComparison.Ordinal), "后台统计包含两处匹配");
        SourceEditor.Select(0, 0);
        await FindMatchAsync(false);
        Check(SourceEditor.SelectionStart == sample.IndexOf("value", StringComparison.Ordinal), "下一处保留 UTF-16 位置");
        await FindMatchAsync(true);
        Check(SourceEditor.SelectionStart == sample.LastIndexOf("value", StringComparison.Ordinal), "上一处从首项回绕至末项");
        FindRegex.IsChecked = true;
        FindText.Text = "value (\\d+)";
        ReplaceText.Text = "counter=$1";
        await ReplaceMatchesAsync(true);
        Check(SourceEditor.Text == "// 中文 😀\r\ncounter=12\r\ncounter=34\r\n", "后台替换计划保留捕获组和 CRLF");
        SourceEditor.Undo();
        Check(SourceEditor.Text == sample, "全部替换仍可一次撤销");
        SourceEditor.Select(sample.IndexOf("value 12", StringComparison.Ordinal), "value 12".Length);
        await ReplaceMatchesAsync(false);
        Check(SourceEditor.Text == sample.Replace("value 12", "counter=12", StringComparison.Ordinal) &&
              SourceEditor.SelectedText == "value 34", "单次替换保留捕获组并选中下一处");
        SourceEditor.Undo();
        await findGate.WaitAsync();
        Task single;
        try
        {
            SourceEditor.Select(sample.IndexOf("value 12", StringComparison.Ordinal), "value 12".Length);
            single = ReplaceMatchesAsync(false);
            SourceEditor.Select(sample.IndexOf("value 34", StringComparison.Ordinal), "value 34".Length);
        }
        finally
        {
            findGate.Release();
        }
        await single;
        Check(SourceEditor.Text == sample && SourceEditor.SelectedText == "value 34", "准备替换期间改选其他命中，不覆盖新选区");
        FindText.Text = "[";
        await ReplaceMatchesAsync(true);
        Check(SourceEditor.Text == sample && FindStatus.Text.Contains("失败", StringComparison.Ordinal), "非法正则不产生部分写入");
        FindRegex.IsChecked = false;
        FindText.Text = "value";
        ReplaceText.Text = "counter";
        await UpdateFindStatusAsync();
        await findGate.WaitAsync();
        Task replacement;
        try
        {
            replacement = ReplaceMatchesAsync(true);
            SourceEditor.AppendText("new draft\r\n");
        }
        finally
        {
            findGate.Release();
        }
        await replacement;
        Check(SourceEditor.Text == sample + "new draft\r\n", "搜索期间继续编辑会取消旧替换计划");
        await findGate.WaitAsync();
        Task stale;
        try
        {
            stale = FindMatchAsync(false);
            ShowSource(new SourceDocument("src/other_find.txt", "other document", Encoding.UTF8, "preview", false));
        }
        finally
        {
            findGate.Release();
        }
        await stale;
        Check(SourceEditor.Text == "other document" && SourceEditor.SelectionLength == 0, "切换文件后迟到结果不能修改选择");
        SourceEditor.Text = new string('a', 4000) + "!";
        FindRegex.IsChecked = true;
        FindText.Text = "(a+)+$";
        var clock = Stopwatch.StartNew();
        var pathological = UpdateFindStatusAsync();
        var heartbeat = await Dispatcher.InvokeAsync(() => (Elapsed: clock.Elapsed.TotalMilliseconds, Pending: !pathological.IsCompleted), DispatcherPriority.Normal);
        await pathological;
        Check(heartbeat.Pending, "高回溯正则执行时 UI 调度仍可运行");
        Check(FindStatus.Text.Contains("查找无效", StringComparison.Ordinal), "高回溯正则仍受到原有超时保护");
        CheckReplacementAnchors(Check);
        var safe = string.Concat(Enumerable.Repeat("value_123456\r\n", 6_000));
        SourceEditor.Text = safe;
        FindText.Text = @"\r\n";
        ReplaceText.Text = "";
        await UpdateFindStatusAsync();
        var unchangedVersion = SourceEditor.Document.Version;
        await ReplaceMatchesAsync(true);
        Check(SourceEditor.Document.Version == unchangedVersion && FindStatus.Text.Contains("65,536") &&
              ReplaceAllButton.IsEnabled, "拒绝合并出超长行，不修改文档或阻止修正后重试");
        const string line = "value = read_channel_buffer(channel_index);\r\n";
        const int matchCount = 40000;
        const int jumps = 32;
        SourceEditor.Text = string.Concat(Enumerable.Repeat(line, matchCount));
        SourceEditor.Select(0, 0);
        FindRegex.IsChecked = false;
        FindText.Text = "value";
        await UpdateFindStatusAsync();
        Check(FindStatus.Text.Contains($"{matchCount} 处", StringComparison.Ordinal), "大文件统计全部匹配");
        var initialResult = findResult;
        var startBytes = GC.GetTotalAllocatedBytes(precise: true);
        var navigation = Stopwatch.StartNew();
        for (var index = 0; index < jumps; index++)
        {
            await FindMatchAsync(false);
        }
        var navigationMilliseconds = navigation.Elapsed.TotalMilliseconds;
        var navigationBytes = GC.GetTotalAllocatedBytes(precise: true) - startBytes;
        Check(initialResult is not null && ReferenceEquals(initialResult, findResult), "连续定位复用同一份完整匹配结果");
        Check(SourceEditor.SelectionStart == (jumps - 1) * line.Length && SourceEditor.SelectedText == "value", "大文件连续跳转保持顺序");
        SourceEditor.Select(line.Length, 2);
        await FindMatchAsync(false);
        Check(SourceEditor.SelectionStart == line.Length && SourceEditor.SelectionLength == 5, "部分选中时先选完整匹配");
        SourceEditor.Select(SourceEditor.Document.TextLength, 0);
        await FindMatchAsync(false);
        Check(SourceEditor.SelectionStart == 0, "从文件末尾向后回绕至首项");
        var bulk = await MeasureBulkReplaceAsync(line, matchCount, Check);
        SourceEditor.Document.Replace(0, 5, "VALUE");
        Check(findResult is null, "等长编辑立即释放过期匹配结果");
        await UpdateFindStatusAsync();
        FindCase.IsChecked = true;
        await FindMatchAsync(false);
        Check(SourceEditor.SelectionStart == line.Length && findResult?.Matches.Count == matchCount - 1, "大小写切换使用新查询");
        FindCase.IsChecked = false;
        SourceEditor.Text = sample;
        FindRegex.IsChecked = true;
        FindText.Text = "(?=value)";
        SourceEditor.Select(sample.IndexOf("value", StringComparison.Ordinal), 0);
        await FindMatchAsync(false);
        Check(SourceEditor.SelectionStart == sample.LastIndexOf("value", StringComparison.Ordinal) && SourceEditor.SelectionLength == 0, "零宽匹配可跳至下一处");
        FindRegex.IsChecked = false;
        FindText.Text = "value";
        await UpdateFindStatusAsync();
        var custom = ThemeService.Dark with
        {
            Id = "custom-find",
            Colors = new(ThemeService.Dark.Colors)
            {
                ["Accent"] = "#B04FE0",
                ["OnAccent"] = "#FFFFFF"
            }
        };
        foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light, custom })
        {
            ApplyTheme(theme);
            if (theme == custom)
            {
                Resources["WorkbenchFontSize"] = 18.0;
            }
            UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.Render);
            Check(FindStatus.IsVisible && ReplaceAllButton.IsVisible && ReplaceAllButton.IsEnabled, theme.Id + " 查找状态与替换按钮可用");
            Render(this, Path.Combine(directory, theme.Id + ".png"));
        }
        await CheckFoldedReplacementAsync(Check);
        CloseFind_Click(this, new RoutedEventArgs());
        Check(!findTimer.IsEnabled && FindPanel.Visibility == Visibility.Collapsed && findResult is null, "关闭查找面板停止扫描并释放匹配结果");
        // 夹具没有磁盘工程；恢复测试缓冲区后关闭，避免草稿确认窗口阻塞自动验收退出。
        foreach (var document in editorDocuments)
        {
            document.Buffer.Text = document.Source.Text;
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "result.json"), JsonSerializer.Serialize(new
        {
            passed = true,
            checks,
            heartbeatMilliseconds = heartbeat.Elapsed,
            navigation = new
            {
                documentLength = line.Length * matchCount,
                matchCount,
                jumps,
                navigationBytes,
                navigationMilliseconds
            },
            bulk,
            hardware = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private async Task<object> MeasureBulkReplaceAsync(string line, int count, Action<bool, string> check)
    {
        var document = SourceEditor.Document;
        var original = document.Text;
        var expected = original.Replace("value", "counter", StringComparison.Ordinal);
        var anchor = document.CreateAnchor(line.Length * (count / 2) + 8);
        var changes = 0;
        var watch = new Stopwatch();
        long bytes = 0, start = 0;
        void Begin(object? sender, EventArgs args)
        {
            start = GC.GetAllocatedBytesForCurrentThread();
            watch.Start();
        }
        void End(object? sender, EventArgs args)
        {
            watch.Stop();
            bytes += GC.GetAllocatedBytesForCurrentThread() - start;
        }
        void Change(object? sender, EventArgs args) => changes++;
        document.UpdateStarted += Begin;
        document.UpdateFinished += End;
        document.Changed += Change;
        try
        {
            ReplaceText.Text = "counter";
            var total = Stopwatch.StartNew();
            await ReplaceMatchesAsync(true);
            var replace = new
            {
                changes,
                bytes,
                uiMs = watch.Elapsed.TotalMilliseconds,
                totalMs = total.Elapsed.TotalMilliseconds
            };
            check(document.Text == expected && !anchor.IsDeleted &&
                  anchor.Offset == line.Length * (count / 2) + 8 + 2 * (count / 2 + 1),
                "四万次替换保留未命中区间的位置锚点");
            changes = 0;
            bytes = 0;
            watch.Reset();
            total.Restart();
            SourceEditor.Undo();
            var undo = new
            {
                changes,
                bytes,
                uiMs = watch.Elapsed.TotalMilliseconds,
                totalMs = total.Elapsed.TotalMilliseconds
            };
            check(replace.changes == 1 && undo.changes == 1, "密集替换及撤销各只触发一个文档变更");
            check(document.Text == original && !anchor.IsDeleted && anchor.Offset == line.Length * (count / 2) + 8,
                "大批量替换一次撤销恢复正文和位置锚点");
            return new
            {
                count,
                replace,
                undo
            };
        }
        finally
        {
            document.UpdateStarted -= Begin;
            document.UpdateFinished -= End;
            document.Changed -= Change;
        }
    }

    private async Task CheckFoldedReplacementAsync(Action<bool, string> check)
    {
        var text = "void loop(void)\r\n{\r\n" + string.Concat(Enumerable.Repeat("    consume(value);\r\n", 64)) + "}\r\n";
        ShowSource(new SourceDocument("src/bulk.c", text, Encoding.UTF8, "preview", false));
        await sourceFolding!.SetFoldedAsync(true, true);
        var fold = sourceFolding.Manager!.AllFoldings.Single();
        var start = fold.StartOffset;
        var end = fold.EndOffset;
        check(fold.IsFolded, "批量替换前函数保持折叠");
        FindText.Text = "value";
        ReplaceText.Text = "sample_value";
        await ReplaceMatchesAsync(true);
        await sourceFolding.RefreshAsync();
        fold = sourceFolding.Manager.AllFoldings.Single();
        check(fold.IsFolded && fold.StartOffset == start && fold.EndOffset == end + 64 * "sample_".Length,
            "折叠区域内替换后保持折叠并更新边界");
        SourceEditor.Undo();
        await sourceFolding.RefreshAsync();
        fold = sourceFolding.Manager.AllFoldings.Single();
        check(fold.IsFolded && fold.StartOffset == start && fold.EndOffset == end && SourceEditor.Text == text,
            "撤销恢复折叠区域边界和正文");
        diagnosticDebounce.Stop();
    }

    private static void CheckReplacementAnchors(Action<bool, string> check)
    {
        var text = "前缀😀\r\n" + string.Concat(Enumerable.Repeat("ab12ab3 模块\r\n", 40)) + "后缀";
        foreach (var (pattern, replacement) in new[] { ("ab(\\d+)", "x$1"), ("(?=ab)", "长"), ("ab", ""), ("(\\d+)", "$1$1") })
        {
            var edits = TextSearchService.Find(text, new(pattern, RegularExpression: true), replacement);
            // 删除用例只改中间一段，其余用例跨越全文。
            if (pattern == "ab")
            {
                edits = edits.Skip(20).Take(40).ToArray();
            }
            var plan = EditorReplacementPlan.Prepare(text, edits, null, CancellationToken.None)!;
            var original = new TextDocument(text);
            var merged = new TextDocument(text);
            static TextAnchor[] Anchors(TextDocument document) => Enumerable.Range(0, document.TextLength + 1)
                .SelectMany(offset => Enum.GetValues<AnchorMovementType>().Select(movement =>
                {
                    var anchor = document.CreateAnchor(offset);
                    anchor.MovementType = movement;
                    anchor.SurviveDeletion = movement != AnchorMovementType.Default;
                    return anchor;
                })).ToArray();
            var expected = Anchors(original);
            var actual = Anchors(merged);
            bool Same() => original.Text == merged.Text && expected.Zip(actual).All(pair =>
                pair.First.IsDeleted == pair.Second.IsDeleted && (pair.First.IsDeleted || pair.First.Offset == pair.Second.Offset));
            using (original.RunUpdate())
            {
                foreach (var edit in edits.Reverse())
                {
                    original.Replace(edit.Start, edit.Length, edit.Replacement);
                }
            }
            plan.Apply(merged);
            check(Same(), $"批量替换与逐条替换的锚点一致 · {pattern}");
            original.UndoStack.Undo();
            merged.UndoStack.Undo();
            check(Same(), $"一次撤销后的锚点一致 · {pattern}");
            original.UndoStack.Redo();
            merged.UndoStack.Redo();
            check(Same(), $"一次重做后的锚点一致 · {pattern}");
        }
        var combining = "a" + new string('\u0301', 130) + "x" + new string('\u0301', 130);
        try
        {
            EditorReplacementPlan.Prepare(combining, [new(131, 1, "")], null, CancellationToken.None);
            throw new InvalidOperationException("替换后拼接成超长组合字符，应拦截。");
        }
        catch (StudioXException ex) when (ex.Code == "EDITOR_TEXT_COMPLEXITY")
        {
            check(true, "替换前连同两侧正文校验 Unicode 组合字符");
        }
    }
}
