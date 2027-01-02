namespace StudioX.Desktop;

using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Foundation;

public partial class MainWindow
{
    internal async Task RenderMarkdownPreviewAsync(string directory)
    {
        var checks = new List<string>();
        void Check(bool ok, string label)
        {
            if (!ok)
            {
                throw new InvalidOperationException(label);
            }
            checks.Add(label);
        }
        async Task Layout()
        {
            UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.ContextIdle);
            UpdateLayout();
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string Body() => new TextRange(MarkdownPreview.Document.ContentStart, MarkdownPreview.Document.ContentEnd).Text;

        var fixture = Path.Combine(directory, "motor_control");
        Directory.CreateDirectory(Path.Combine(fixture, "docs"));
        const string source = """
            # 电机控制板

            固件适配 **STM32F407**，通过 `USART2` 输出采样值。[查看接口说明](docs/接口.MARKDOWN#引脚)

            ## 接线

            | 信号 | 引脚 | 用途 |
            | --- | --- | --- |
            | PWM | PA8 | 电机调速 |
            | TX | PA2 | 串口输出 |

            ## 快速开始

            1. 检查供电与接线。
            2. 打开 [主程序](main.c#L2) 设置初始值。

            ```c
            #define PWM_HZ 1000
            // # 代码行
            motor_init(PWM_HZ);
            ```

            > 变更参数后请保存工程。

            - [x] 完成引脚配置
            - [ ] 记录测试数据
            """;
        var original = source.ReplaceLineEndings("\r\n");
        var readme = Path.Combine(fixture, "README.md");
        await File.WriteAllTextAsync(readme, original, new UTF8Encoding(true));
        await File.WriteAllTextAsync(Path.Combine(fixture, "main.c"), "// startup\nint main(void) { return 0; }");
        await File.WriteAllTextAsync(Path.Combine(fixture, "docs", "接口.MARKDOWN"), "# 接口\n\n## 引脚\n\n[说明](../README.md)");
        projectDirectory = fixture;
        WindowProjectTitle.Text = "motor_control";
        Width = 1480;
        Height = 1000;
        BottomRow.Height = new GridLength(96);
        try
        {
            await PopulateProjectTreeAsync("motor_control");
            await OpenSourceAsync("README.md", default);
            var read = activeEditor!;
            SetOutlineVisible(true, false);
            await Layout();
            Check(MarkdownPreview.IsVisible && !SourceEditor.IsVisible && !read.IsDirty &&
                MarkdownView == MarkdownMode.Preview && Body().Contains("电机控制板", StringComparison.Ordinal), "已有文档默认预览，不产生编辑");
            Check(MarkdownPreview.Document.Blocks.OfType<Paragraph>().Any(p => Equals(p.Tag, "接线")) &&
                Body().Contains("#define PWM_HZ", StringComparison.Ordinal), "标题与围栏代码");
            outlineTimer.Stop();
            await RefreshOutlineAsync();
            var first = (EditorOutlineNode)OutlineTree.Items[0];
            Check(first.Children.Count == 2 && first.Children[0].Label == "接线", "目录层级与围栏排除");
            await Layout();
            Render(this, Path.Combine(directory, "reading.png"));
            File.Copy(Path.Combine(directory, "reading.png"), Path.Combine(fixture, "docs", "接线.png"));
            var images = new MarkdownImages(fixture, "README.md", message => throw new InvalidOperationException(message));
            Check(images.Load("docs/接线.png") is { IsFrozen: true } && images.Load("https://example.com/a.png") is null,
                "工程内图片可读取且不加载外部图片");
            await NavigateOutlineAsync(first.Children[0].Symbol!);
            Check(SourceEditor.IsVisible && SourceEditor.TextArea.Caret.Line == 5 && !read.IsDirty, "从目录跳转到原文");
            Click(MarkdownSplitButton);
            read.Buffer.Insert(read.Buffer.TextLength, "\r\n\r\n## 新增章节\r\n\r\n草稿内容");
            await Task.Delay(460);
            await Layout();
            Check(SourceEditor.IsVisible && MarkdownPreview.IsVisible && Body().Contains("草稿内容", StringComparison.Ordinal) &&
                await File.ReadAllTextAsync(readme) == original, "分栏同步草稿但不写入磁盘");
            foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light })
            {
                ApplyTheme(theme);
                await Layout();
                Render(this, Path.Combine(directory, "split-" + theme.Id + ".png"));
            }
            await OpenSourceAsync("main.c", default);
            await Layout();
            Check(!MarkdownPreview.IsVisible && !MarkdownModes.IsVisible && SourceEditor.IsVisible && !SourceEditor.WordWrap && BuildAssemblyButton.IsVisible,
                "切换 C 文件恢复原工作台");
            await OpenSourceAsync("README.md", default);
            await Layout();
            Check(activeEditor == read && MarkdownView == MarkdownMode.Split && read.IsDirty && SourceEditor.CanUndo,
                "切回保留文档实例、视图、草稿和撤销栈");
            SourceEditor.Undo();
            Check(!read.IsDirty && read.Buffer.Text == original, "撤销正确恢复编辑基线");
            SourceEditor.Redo();
            await SaveEditorAsync(fixture, read, default);
            var bytes = await File.ReadAllBytesAsync(readme);
            Check(bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) && !read.IsDirty &&
                (await File.ReadAllTextAsync(readme)).StartsWith(original, StringComparison.Ordinal), "保存保留 UTF-8 BOM 和 CRLF");
            Click(MarkdownPreviewButton);
            NavigateMarkdown(read, "docs/接口.MARKDOWN#引脚");
            await pendingOperation;
            await Layout();
            Check(activeDocument?.RelativePath == "docs/接口.MARKDOWN" && MarkdownPreview.IsVisible && Body().Contains("引脚", StringComparison.Ordinal),
                "相对文档链接与大写扩展名");
            NavigateMarkdown(activeEditor!, "../main.c#L2");
            await pendingOperation;
            Check(activeDocument?.RelativePath == "main.c" && SourceEditor.TextArea.Caret.Line == 2, "从文档跳转到工程源码行");
            foreach (var path in new[] { "../other.md", "%2e%2e/other.md", "file:///d:/data", "//server/path", ".git/config", ".studiox/project.json" })
            {
                try
                {
                    ProjectMarkdown.Resolve(fixture, "README.md", path);
                }
                catch (StudioXException)
                {
                    Check(true, "拒绝 " + path);
                    continue;
                }
                throw new InvalidOperationException(path);
            }
            await CreateExplorerEntryCoreAsync("", MarkdownEntryName("使用说明"), false, default);
            await Layout();
            Check(activeDocument?.RelativePath == "使用说明.md" && MarkdownView == MarkdownMode.Source &&
                SourceEditor.IsVisible && !SourceEditor.IsReadOnly, "新建空文档直接编辑");
            SourceEditor.Text = "# 使用说明\n\n测试";
            Click(MarkdownSplitButton);
            Width = 1000;
            Height = 670;
            ApplyTypography(typographySettings with
            {
                FontSize = 24
            });
            await Layout();
            Check(SourceEditor.ActualWidth > 100 && MarkdownPreview.ActualWidth > 100 &&
                (MarkdownModePicker.IsVisible || MarkdownPreviewButton.IsVisible), "窄窗大字号可切换视图");
            Render(this, Path.Combine(directory, "compact.png"));
            SourceEditor.AppendText(string.Concat(Enumerable.Range(1, 50).Select(n => $"\n\n## 第{n}节\n\n正文")));
            Click(MarkdownPreviewButton);
            await Layout();
            Check(MarkdownScroll is { ScrollableHeight: > 0 }, "长文档可以滚动");
            MarkdownScroll!.ScrollToEnd();
            await Layout();
            var offset = MarkdownScroll.VerticalOffset;
            await OpenSourceAsync("main.c", default);
            await Layout();
            await OpenSourceAsync("使用说明.md", default);
            await Layout();
            Check(offset > 0 && Math.Abs(MarkdownScroll!.VerticalOffset - offset) <= 2, "切换标签后恢复阅读位置");
            ShowFindReplace(false);
            await Layout();
            Check(SourceEditor.IsVisible && FindPanel.IsVisible, "预览查找自动定位到源码");
            await File.WriteAllLinesAsync(Path.Combine(directory, "result.txt"), new[] { $"PASS {checks.Count}" }.Concat(checks));
        }
        finally
        {
            ClearEditorDocuments();
            projectDirectory = null;
        }
    }
}
