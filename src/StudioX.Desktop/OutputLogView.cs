namespace StudioX.Desktop;

using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using StudioX.Application.Output;

/// <summary>可选择复制的彩色只读输出，复用 IDE 现有文本渲染器。</summary>
public sealed class OutputLogView : TextEditor
{
    private TextAnchor? progressAnchor;
    public OutputLogView()
    {
        IsReadOnly = true;
        Document.UndoStack.SizeLimit = 0;
        ShowLineNumbers = false;
        Options.EnableHyperlinks = false;
        Options.EnableEmailHyperlinks = false;
        TextArea.TextView.LineTransformers.Add(new OutputLogColorizer(this));
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "复制", Command = ApplicationCommands.Copy, CommandTarget = TextArea });
        menu.Items.Add(new MenuItem { Header = "全选", Command = ApplicationCommands.SelectAll, CommandTarget = TextArea });
        ContextMenu = menu;
        TextChanged += (_, _) =>
        {
            if (Document.TextLength == 0)
            {
                progressAnchor = null;
            }
        };
    }

    /// <summary>诊断插在活动进度行之前，后续刷新不会覆盖它们。</summary>
    public void AppendLogLine(string text)
    {
        if (ProgressLine() is { } line)
        {
            Document.Insert(line.Offset, text.TrimEnd('\r', '\n') + "\n");
        }
        else
        {
            AppendText((NeedsLineBreak() ? "\n" : "") + text.TrimEnd('\r', '\n') + "\n");
        }
    }

    internal void AppendDeviceFrame(string text)
    {
        AppendText(text);
        // 只删除过期前缀，避免每帧将整个文档复制为字符串再重新设置文本。
        if (Document.TextLength > 12000)
        {
            Document.Remove(0, Document.TextLength - 8000);
        }
        ScrollToEnd();
    }

    internal bool FollowingTail
    {
        get
        {
            if (SelectionLength > 0)
            {
                return false;
            }
            var scroll = Template?.FindName("PART_ScrollViewer", this) as ScrollViewer;
            return scroll is null || scroll.VerticalOffset >= scroll.ExtentHeight - scroll.ViewportHeight - 12;
        }
    }

    public void UpdateProgress(string text)
    {
        var follow = FollowingTail;
        if (ProgressLine() is { } line)
        {
            Document.Replace(line.Offset, line.Length, text);
        }
        else
        {
            if (NeedsLineBreak())
            {
                AppendText("\n");
            }
            var offset = Document.TextLength;
            AppendText(text + "\n");
            progressAnchor = Document.CreateAnchor(offset);
            progressAnchor.MovementType = AnchorMovementType.AfterInsertion;
            progressAnchor.SurviveDeletion = true;
        }
        if (follow)
        {
            ScrollToEnd();
        }
    }

    public void CommitProgress() => progressAnchor = null;
    // Text 会复制整份日志；高频输出只需读取末尾字符，避免随日志长度反复分配。
    private bool NeedsLineBreak() => Document.TextLength > 0 && Document.GetCharAt(Document.TextLength - 1) != '\n';
    private DocumentLine? ProgressLine() => progressAnchor is { IsDeleted: false } anchor && anchor.Offset < Document.TextLength
        ? Document.GetLineByOffset(anchor.Offset) : null;
    internal Brush BrushFor(OutputTone tone) => TryFindResource(tone switch
    {
        OutputTone.Information => "Accent",
        OutputTone.Success => "DiagnosticSuccess",
        OutputTone.Warning => "DiagnosticWarning",
        OutputTone.Error => "DiagnosticError",
        _ => "Text"
    }) as Brush ?? Foreground;
    public void RefreshTheme() => TextArea.TextView.Redraw();
}
