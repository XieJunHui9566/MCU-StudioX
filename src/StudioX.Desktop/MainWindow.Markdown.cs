namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Document;

public partial class MainWindow
{
    private readonly DispatcherTimer markdownTimer = new() { Interval = TimeSpan.FromMilliseconds(280) };
    private EditorDocumentSession? markdownSession;
    private string? markdownPath;
    private ITextSourceVersion? markdownVersion;
    private bool changingMarkdownMode;
    private bool markdownStacked;
    private MarkdownMode MarkdownView => markdownSession?.MarkdownView ?? MarkdownMode.Source;
    private ScrollViewer? MarkdownScroll => MarkdownPreview.Template?.FindName("PART_ContentHost", MarkdownPreview) as ScrollViewer;

    private void InitializeMarkdown()
    {
        markdownTimer.Tick += (_, _) => RenderMarkdown();
        Closed += (_, _) => markdownTimer.Stop();
        DocumentBody.SizeChanged += (_, _) =>
        {
            if (MarkdownView == MarkdownMode.Split && markdownStacked != (DocumentBody.ActualWidth < 540))

            {
                LayoutMarkdown();
            }
        };
    }

    private void CaptureMarkdownOffset()
    {
        if (markdownSession is { } session && MarkdownView != MarkdownMode.Source && MarkdownScroll is { } scroll)

        {
            session.PreviewOffset = scroll.VerticalOffset;
        }
    }

    private void BindMarkdown()
    {
        var next = CodeLanguage.IsMarkdown(activeDocument?.RelativePath) ? activeEditor : null;
        if (markdownSession == next && markdownPath == next?.Source.RelativePath)
        {
            if (next is not null && MarkdownView != MarkdownMode.Source && markdownVersion != next.Buffer.Version)

            {
                RenderMarkdown();
            }
            return;
        }
        markdownTimer.Stop();
        markdownSession = next;
        markdownPath = next?.Source.RelativePath;
        markdownVersion = null;
        MarkdownPreview.Document = null;
        SourceEditor.WordWrap = next is not null;
        if (next is not null)

        {
            next.MarkdownView ??= next.Buffer.TextLength == 0 ? MarkdownMode.Source : MarkdownMode.Preview;
        }
        LayoutMarkdown();
        FitEditorActions();
        if (MarkdownView != MarkdownMode.Source)
        {
            RenderMarkdown();
        }
    }

    private void QueueMarkdownPreview(EditorDocumentSession session)
    {
        if (markdownSession != session || MarkdownView == MarkdownMode.Source)
        {
            return;
        }
        markdownTimer.Stop();
        markdownTimer.Start();
    }

    private void MarkdownMode_Click(object sender, RoutedEventArgs e) =>
        SetMarkdownMode(sender == MarkdownSourceButton ? MarkdownMode.Source :
            sender == MarkdownSplitButton ? MarkdownMode.Split : MarkdownMode.Preview);

    private void MarkdownModePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!changingMarkdownMode && sender is ComboBox { SelectedIndex: >= 0 and <= 2 } picker)

        {
            SetMarkdownMode((MarkdownMode)picker.SelectedIndex);
        }
    }

    private void FocusDocument()
    {
        if (MarkdownView == MarkdownMode.Preview)
        {
            MarkdownPreview.Focus();
        }
        else
        {
            SourceEditor.Focus();
        }
    }

    private void ShowMarkdownSourceForNavigation()
    {
        if (MarkdownView != MarkdownMode.Preview)
        {
            return;
        }
        SetMarkdownMode(MarkdownMode.Source);
        SourceEditor.UpdateLayout();
    }

    private void SetMarkdownMode(MarkdownMode mode)
    {
        if (markdownSession is not { } session || activeEditor != session)
        {
            return;
        }
        CaptureMarkdownOffset();
        if (mode == MarkdownMode.Preview)
        {
            CloseCodeAssistance();
            if (FindPanel.Visibility == Visibility.Visible)
            {
                CloseFind_Click(this, new RoutedEventArgs());
            }
        }
        session.MarkdownView = mode;
        LayoutMarkdown();
        FitEditorActions();
        if (mode == MarkdownMode.Source)
        {
            markdownTimer.Stop();
        }
        else
        {
            RenderMarkdown();
        }
        FocusDocument();
    }

    private void FitMarkdownActions()
    {
        var markdown = markdownSession is not null;
        var compact = EditorSurface.ActualWidth < 120 + 12 * typographySettings.FontSize;
        MarkdownModes.Visibility = markdown && !compact ? Visibility.Visible : Visibility.Collapsed;
        MarkdownModePicker.Visibility = markdown && compact ? Visibility.Visible : Visibility.Collapsed;
        BuildAssemblyButton.Visibility = markdown ? Visibility.Collapsed : Visibility.Visible;
        EditorUndoTools.Visibility = markdown && (MarkdownView == MarkdownMode.Preview ||
            EditorSurface.ActualWidth < 320 + 15 * typographySettings.FontSize) ? Visibility.Collapsed : Visibility.Visible;
        if (markdown)
        {
            OutlineToggle.Content = "目录";
        }
        AutomationProperties.SetName(OutlineToggle, markdown ? "文档目录" : "文件结构");
    }

    private void LayoutMarkdown()
    {
        var mode = MarkdownView;
        var split = mode == MarkdownMode.Split;
        markdownStacked = split && DocumentBody.ActualWidth < 540;
        var columns = DocumentBody.ColumnDefinitions;
        var rows = DocumentBody.RowDefinitions;
        var star = new GridLength(1, GridUnitType.Star);
        var zero = new GridLength(0);
        var divider = new GridLength(4);
        // 窄分组改为上下布局，避免预览挤掉源码和右侧的文档目录。
        columns[0].MinWidth = columns[2].MinWidth = split && !markdownStacked ? 120 : 0;
        rows[0].MinHeight = rows[2].MinHeight = markdownStacked ? 36 : 0;
        columns[0].Width = mode == MarkdownMode.Preview ? zero : star;
        columns[1].Width = split && !markdownStacked ? divider : zero;
        columns[2].Width = mode == MarkdownMode.Source || markdownStacked ? zero : star;
        rows[0].Height = star;
        rows[1].Height = markdownStacked ? divider : zero;
        rows[2].Height = markdownStacked ? star : zero;
        Grid.SetColumn(MarkdownDivider, markdownStacked ? 0 : 1);
        Grid.SetRow(MarkdownDivider, markdownStacked ? 1 : 0);
        Grid.SetColumn(MarkdownPreview, markdownStacked ? 0 : 2);
        Grid.SetRow(MarkdownPreview, markdownStacked ? 2 : 0);
        MarkdownDivider.ResizeDirection = markdownStacked ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        MarkdownDivider.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        SourceEditor.Visibility = mode == MarkdownMode.Preview ? Visibility.Collapsed : Visibility.Visible;
        MarkdownPreview.Visibility = mode == MarkdownMode.Source ? Visibility.Collapsed : Visibility.Visible;
        changingMarkdownMode = true;
        try
        {
            MarkdownModePicker.SelectedIndex = (int)mode;
        }
        finally
        {
            changingMarkdownMode = false;
        }
        var buttons = new[] { MarkdownSourceButton, MarkdownSplitButton, MarkdownPreviewButton };
        for (var i = 0; i < buttons.Length; i++)
        {
            var button = buttons[i];
            if (i == (int)mode)
            {
                button.SetResourceReference(BackgroundProperty, "SelectionSurface");
                button.SetResourceReference(ForegroundProperty, "Accent");
            }
            else
            {
                button.ClearValue(BackgroundProperty);
                button.ClearValue(ForegroundProperty);
            }
            AutomationProperties.SetItemStatus(button, i == (int)mode ? "当前视图" : "");
        }
    }

    private void RenderMarkdown(string? anchor = null)
    {
        markdownTimer.Stop();
        if (markdownSession is not { } session || activeEditor != session || MarkdownView == MarkdownMode.Source)
        {
            return;
        }
        try
        {
            if (session.Buffer.TextLength > ProjectMarkdownRenderer.MaxCharacters)

            {
                throw new InvalidOperationException("文档超过预览大小限制。");
            }
            if (markdownVersion != session.Buffer.Version || MarkdownPreview.Document is null)
            {
                if (MarkdownPreview.Document is not null && MarkdownPreview.IsVisible)
                {
                    CaptureMarkdownOffset();
                }
                var images = new MarkdownImages(projectDirectory ?? "", session.Source.RelativePath, message => Log(message));
                MarkdownPreview.Document = ProjectMarkdownRenderer.Render(session.Buffer.Text,
                    target => NavigateMarkdown(session, target), images.Load);
                markdownVersion = session.Buffer.Version;
            }
            var document = MarkdownPreview.Document;
            Dispatcher.BeginInvoke(() =>
            {
                if (markdownSession != session || MarkdownPreview.Document != document || MarkdownView == MarkdownMode.Source)
                {
                    return;
                }
                if (!string.IsNullOrEmpty(anchor))
                {
                    var slug = ProjectMarkdownRenderer.Anchor(anchor);
                    var heading = document.Blocks.OfType<Paragraph>().FirstOrDefault(block => Equals(block.Tag, slug));
                    if (heading is not null)
                    {
                        heading.BringIntoView();
                    }
                    else
                    {
                        Status.Text = "未找到文档标题 " + anchor;
                    }
                }
                else
                {
                    MarkdownScroll?.ScrollToVerticalOffset(session.PreviewOffset);
                }
            }, DispatcherPriority.Loaded);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log("Markdown 预览失败：" + error);
            Status.Text = "已切换到 Markdown 源码。" + error.Message;
            MarkdownPreview.Document = null;
            markdownVersion = null;
            SetMarkdownMode(MarkdownMode.Source);
        }
    }

    private async void NavigateMarkdown(EditorDocumentSession owner, string target)
    {
        if (owner != activeEditor || owner != markdownSession || !IsActiveSourceTab || closing)
        {
            return;
        }
        await RunAsync(async token =>
        {
            if (Uri.TryCreate(target, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" &&
                string.IsNullOrEmpty(url.UserInfo) && !string.IsNullOrEmpty(url.Host))
            {
                if (MessageBox.Show(this, "在浏览器打开以下链接？\n\n" + url.AbsoluteUri, "打开外部网页",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)

                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
                }
                return;
            }
            var (path, anchor) = ProjectMarkdown.Resolve(RequireProject(), owner.Source.RelativePath, target);
            await OpenSourceAsync(path, token);
            if (!string.Equals(activeDocument?.RelativePath, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (markdownSession is not null)
            {
                if (MarkdownView == MarkdownMode.Source)
                {
                    SetMarkdownMode(MarkdownMode.Preview);
                }
                if (anchor.Length != 0)
                {
                    RenderMarkdown(anchor);
                }
                else
                {
                    MarkdownScroll?.ScrollToTop();
                }
            }
            else if (anchor.StartsWith('L') && int.TryParse(anchor.AsSpan(1), out var line) &&
                line >= 1 && line <= SourceEditor.Document.LineCount)
            {
                editorViewRevision++;
                SourceEditor.CaretOffset = SourceEditor.Document.GetLineByNumber(line).Offset;
                SourceEditor.ScrollToLine(line);
            }
        });
    }
}
