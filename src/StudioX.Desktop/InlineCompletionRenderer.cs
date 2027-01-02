namespace StudioX.Desktop;

using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

/// <summary>仅在可视行上绘制建议，不改变文档、语法高亮、光标位置或撤销记录。</summary>
internal sealed class InlineCompletionRenderer(SafeTextEditor editor) : VisualLineElementGenerator, IBackgroundRenderer
{
    internal sealed record Suggestion(TextDocument Document, ITextSourceVersion Version, int Offset, string Text);
    internal Suggestion? Current
    {
        get; private set;
    }
    internal bool IsDrawn
    {
        get; private set;
    }
    public KnownLayer Layer => KnownLayer.Selection;
    private string[] rows = [];
    private bool reveal;
    private string closing = "";

    internal void Show(Suggestion? value)
    {
        if (Current == value)
        {
            return;
        }
        var previous = Current;
        var wasBlock = rows.Length > 1;
        Current = value;
        rows = value?.Text.Split('\n') ?? [];
        reveal = rows.Length > 1;
        closing = "";
        if (reveal && value is not null)
        {
            var line = value.Document.GetLineByOffset(value.Offset);
            // 最常见的自动配对场景如 { | }。保留原字符的文档长度，在最后一行显示它。
            if (line.EndOffset == value.Offset + 1 && value.Document.GetCharAt(value.Offset) is '}' or ')' or ']')

            {
                closing = value.Document.GetText(value.Offset, 1);
            }
        }
        IsDrawn = false;
        var view = editor.TextArea.TextView;
        // 删除建议也要重排原行，否则取消后可能残留空白。编辑过的文档可能已经缩短。
        if (wasBlock && previous is not null && previous.Document == view.Document)

        {
            view.Redraw(Math.Min(previous.Offset, previous.Document.TextLength), 0);
        }
        if (rows.Length > 1 && value != null && view.Document == value.Document)

        {
            view.Redraw(value.Offset, 0);
        }
        view.InvalidateLayer(Layer);
    }

    // 在真实行末扩展显示高度，后续源码、行号和断点随布局一起下移。占位本身不进入文档。
    public override int GetFirstInterestedOffset(int startOffset)
    {
        if (rows.Length <= 1 || Current is not { } item || CurrentContext.Document != item.Document ||
            item.Document.Version != item.Version)
        {
            return -1;
        }
        var visual = CurrentContext.VisualLine;
        var line = visual.FirstDocumentLine;
        var anchor = line.EndOffset - closing.Length;
        return startOffset <= anchor && line.Offset <= item.Offset && item.Offset <= line.EndOffset &&
            visual.LastDocumentLine == line ? anchor : -1;
    }

    public override VisualLineElement ConstructElement(int offset)
    {
        var view = CurrentContext.TextView;
        var space = new Border { Width = 0, Height = view.DefaultLineHeight * rows.Length, IsHitTestVisible = false };
        TextBlock.SetBaselineOffset(space, view.DefaultBaseline);
        return closing.Length == 0 ? new LineSpace(space) : new InlineObjectElement(1, space);
    }

    private sealed class LineSpace(UIElement element) : InlineObjectElement(0, element)
    {
        // 零长度对象也会占一个视觉列，不能让左右方向键在行末多停一次。
        public override bool HandlesLineBorders => true;
        public override int GetVisualColumn(int relativeTextOffset) => VisualColumn;
        public override int GetNextCaretPosition(int column, LogicalDirection direction, CaretPositioningMode mode) =>
            (direction == LogicalDirection.Forward ? column < VisualColumn : column > VisualColumn) ? VisualColumn : -1;
    }

    private static string ExpandTabs(string row, int column, int tabSize)
    {
        if (!row.Contains('\t'))
        {
            return row;
        }
        var result = new StringBuilder();
        foreach (var c in row)
        {
            if (c == '\t')
            {
                var length = tabSize - column % tabSize;
                result.Append(' ', length);
                column += length;
            }
            else
            {
                result.Append(c);
                column++;
            }
        }
        return result.ToString();
    }

    public void Draw(TextView textView, DrawingContext context)
    {
        IsDrawn = false;
        if (Current is not { } item || !textView.VisualLinesValid ||
            textView.Document != item.Document || item.Version != item.Document.Version)
        {
            return;
        }
        var line = item.Document.GetLineByOffset(item.Offset);
        var visual = textView.GetVisualLine(line.LineNumber);
        if (visual == null || visual.FirstDocumentLine != line || visual.LastDocumentLine != line)
        {
            return;
        }

        var column = visual.GetVisualColumn(line.Length - closing.Length);
        var origin = visual.GetVisualPosition(column, VisualYPosition.Baseline) - textView.ScrollOffset;
        var font = new Typeface(editor.FontFamily, editor.FontStyle, editor.FontWeight, editor.FontStretch);
        var color = (Brush)textView.FindResource("Muted");
        var dpi = VisualTreeHelper.GetDpi(textView).PixelsPerDip;
        var lineHeight = textView.DefaultLineHeight;
        var top = origin.Y - textView.DefaultBaseline;
        var bottom = top + rows.Length * lineHeight;
        var previews = new (FormattedText Text, Point Point)[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            // 首行紧接光标，续行从文档第 1 列起排。自动配对的右括号保留，以箭头标明插入方向。
            var text = ExpandTabs(rows[i], i == 0 ? column : 0, editor.Options.IndentationSize);
            if (i == 0 && item.Offset != line.EndOffset && closing.Length == 0)
            {
                text = "  ← " + text;
            }
            var showClosing = closing.Length != 0 && i == rows.Length - 1;
            if (showClosing)
            {
                text += closing;
            }
            var x = i == 0 ? origin.X : -textView.ScrollOffset.X;
            var preview = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                font, editor.FontSize, color, dpi);
            if (showClosing)
            {
                preview.SetForegroundBrush(editor.Foreground, text.Length - 1, 1);
            }
            if (x < -1 || x + preview.Width > textView.ActualWidth + 1)
            {
                DismissBlock(item);
                return;
            }
            previews[i] = (preview, new Point(x, origin.Y + i * lineHeight - preview.Baseline));
        }
        // 初次显示时刚好在底部，可滚动几行看完整段。用户自行滚动后不再追随。
        var shouldReveal = reveal;
        reveal = false;
        if (top < -1 || bottom > textView.ActualHeight + 1)
        {
            if (shouldReveal && top >= 0 && rows.Length * lineHeight <= textView.ActualHeight)
            {
                var target = textView.VerticalOffset + Math.Ceiling(bottom - textView.ActualHeight);
                textView.Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(Current, item))
                    {
                        editor.ScrollToVerticalOffset(target);
                    }
                }, DispatcherPriority.Loaded);
            }
            else
            {
                DismissBlock(item);
            }
            return;
        }
        // 不允许 Tab 接受截断的建议，也不把灰字画在尚未完成重排的源码上。
        if (rows.Length > 1 && visual.Height + 1 < lineHeight * rows.Length)
        {
            DismissBlock(item);
            return;
        }
        context.PushOpacity(.82);
        foreach (var preview in previews)
        {
            context.DrawText(preview.Text, preview.Point);
        }
        context.Pop();
        IsDrawn = true;
    }

    private void DismissBlock(Suggestion item)
    {
        if (rows.Length <= 1)
        {
            return;
        }
        editor.Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(Current, item) && !IsDrawn)
            {
                Show(null);
            }
        }, DispatcherPriority.Loaded);
    }
}
