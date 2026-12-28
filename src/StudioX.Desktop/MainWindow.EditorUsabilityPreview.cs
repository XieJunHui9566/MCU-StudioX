namespace StudioX.Desktop;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using StudioX.Application;
using StudioX.Application.CodeIntelligence;

public partial class MainWindow
{
    public async Task RenderEditorUsabilityPreviewAsync(string directory)
    {
        var checks = new List<string>();
        void Check(bool passed, string description)
        {
            if (!passed)
            {
                throw new InvalidOperationException(description);
            }
            checks.Add(description);
        }
        const string text = """
            #include <stdint.h>
            #define SAMPLE_COUNT 3
            #define clamp(value) ((value) > 100 ? 100 : (value))

            struct Sensor
            {
                uint16_t value;
                uint8_t status;
            };

            static const uint8_t samples[SAMPLE_COUNT] = {
                10, 20, 30
            };

            int main(void)
            {
                struct Sensor sensor;
                sensor.value = samples[0];
                // Braces in comments { } do not create fold markers.
                const char *message = "Hello { World }";
                while (1)
                {
                    sensor.value = clamp(sensor.value + 1);
                }
            }
            """;
        Check(CodeFolding.Find(text, "C").Length == 4, "函数、结构体、数组和循环均有独立折叠区域");
        Check(CodeFolding.Find("// {\n}\nconst char *s = \"{\";\n", "C").Length == 0, "注释、字符串和未配对括号不产生错误区域");
        Check(CodeFolding.Find("auto value = R\"tag({\n})tag\";\n", "C++").Length == 0, "C++ 原始字符串中的括号不被折叠");
        var large = string.Concat(Enumerable.Repeat("void function(void)\n{\n    while (1) { break; }\n}\n", 10000));
        var watch = Stopwatch.StartNew();
        Check(CodeFolding.Find(large, "C").Length == 10000, "大文件线性扫描完整保留一万个定义");
        var scanMilliseconds = watch.Elapsed.TotalMilliseconds;
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try
            {
                CodeFolding.Find(large, "C", cancelled.Token);
                throw new InvalidOperationException("未取消扫描");
            }
            catch (OperationCanceledException)
            {
                Check(true, "后台扫描支持取消");
            }
        }
        ShowSource(new SourceDocument("src/editor_colors.c", text, Encoding.UTF8, "preview", false));
        var first = activeEditor!;
        await sourceFolding!.RefreshAsync();
        Check(sourceFolding.Manager?.AllFoldings.Count() == 4, "真实源码编辑器已安装折叠边栏");
        var custom = ThemeService.Dark with
        {
            Id = "custom-accent",
            Colors = new(ThemeService.Dark.Colors)
            {
                ["Accent"] = "#F4C95D",
                ["OnAccent"] = "#201C13"
            }
        };
        foreach (var theme in new[] { ThemeService.Dark, ThemeService.Light, custom })
        {
            ApplyTheme(theme);
            await sourceFolding.SetFoldedAsync(false, true);
            SourceEditor.ScrollToHome();
            UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.Render);
            Render(this, Path.Combine(directory, theme.Id + "-expanded.png"));
            await sourceFolding.SetFoldedAsync(true, true);
            Check(sourceFolding.Manager!.AllFoldings.All(folding => folding.IsFolded), theme.Id + " 全部折叠生效");
            UpdateLayout();
            await Dispatcher.InvokeAsync(() =>
            {
            }, DispatcherPriority.Render);
            Render(this, Path.Combine(directory, theme.Id + "-collapsed.png"));
            Check(SourceEditor.Text == text && !SourceEditor.CanUndo, "折叠不改写源码或插入撤销记录");
        }
        ShowSource(new SourceDocument("src/other_editor.c", "int other(void)\n{\n    return 0;\n}\n", Encoding.UTF8, "preview", false));
        await sourceFolding.RefreshAsync();
        var other = activeEditor!;
        ShowDocument(first.Tab);
        await sourceFolding.RefreshAsync();
        Check(sourceFolding.Manager!.AllFoldings.All(folding => folding.IsFolded), "切换标签保留各文件的折叠状态");
        first.Buffer.Insert(0, "// inserted before the collapsed definitions\n");
        await sourceFolding.RefreshAsync();
        ShowDocument(other.Tab);
        ShowDocument(first.Tab);
        await sourceFolding.RefreshAsync();
        Check(sourceFolding.Manager!.AllFoldings.All(folding => folding.IsFolded), "插入行后锚点保持折叠状态，不错折其他区域");
        await sourceFolding.SetFoldedAsync(false, true);
        Check(sourceFolding.Manager.AllFoldings.All(folding => !folding.IsFolded), "全部展开恢复正文");
        Check(CodeFolding.Find("unknown {\ntext\n}", "Text").Length == 0, "未知后缀安全回退");
        first.Buffer.Text = text;
        SourceEditor.FontSize *= 1.3;
        ApplyTheme(ThemeService.Dark);
        UpdateLayout();
        await Dispatcher.InvokeAsync(() =>
        {
        }, DispatcherPriority.Render);
        Render(this, Path.Combine(directory, "large-font.png"));
        ShowSource(new SourceDocument("src/typing.c", large, Encoding.UTF8, "preview", false));
        var typing = activeEditor!;
        Check(CanAssist && !typing.IsDirty, "大文件启用自动补全，打开时未修改");
        typing.Buffer.Replace(0, 1, "V");
        Check(typing.IsDirty, "等长替换能识别修改");
        SourceEditor.Undo();
        Check(!typing.IsDirty, "撤销等长替换可恢复保存基线");
        var path = typing.Source.RelativePath;
        buildDiagnostics[path] = (large, [new(path, 1, 1, false, "preview")], "构建");
        RefreshDiagnosticMarkers();
        Check(problemRows.Length == 1 && diagnosticRenderer?.Markers.Count == 1, "输入前显示当前文档的构建诊断");
        SourceEditor.CaretOffset = 5;
        SourceEditor.TextArea.PerformTextInput("P");
        Check(typing.IsDirty && typing.Label.Text.EndsWith('•'), "输入后标签立即提示未保存");
        Check(problemRows.Length == 0 && diagnosticRenderer?.Markers.Count == 0, "输入后立即清除旧问题和行内标记");
        // 同一调度周期连续输入，统计 UI 线程的同步开销，不包含停笔后的后台分析。
        const int keys = 64;
        watch.Restart();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < keys; i++)
        {
            SourceEditor.TextArea.PerformTextInput(i % 2 == 0 ? "1" : "x");
        }
        var typingBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        var typingMilliseconds = watch.Elapsed.TotalMilliseconds;
        Check(typing.Buffer.TextLength == large.Length + keys + 1 && diagnosticDebounce.IsEnabled, "连续输入保留全部字符并等待停笔分析");
        // 以半份 UTF-16 正文为单键分配上限，避免把机器速度作为通过条件。
        Check(typingBytes < (long)large.Length * sizeof(char) * keys / 2, "连续输入不会逐键复制整份文档");
        typing.Buffer.Remove(5, keys + 1);
        Check(!typing.IsDirty && !typing.Label.Text.EndsWith('•'), "恢复原文后移除未保存标记");
        diagnosticDebounce.Stop();
        EditorSynchronizer.Apply(typing, typing.Source with
        {
            Text = "int updated;\n",
            DiskHash = "updated"
        });
        Check(!typing.IsDirty && diagnosticDebounce.IsEnabled, "磁盘同步后重新安排分析，保留已保存状态");
        var outline = await CheckOutlineRenderingAsync(directory, custom, Check);
        await File.WriteAllTextAsync(Path.Combine(directory, "result.json"), JsonSerializer.Serialize(new
        {
            passed = true,
            checks,
            scanMilliseconds,
            typing = new
            {
                documentLength = large.Length,
                keys,
                typingBytes,
                typingMilliseconds
            },
            outline,
            hardware = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
