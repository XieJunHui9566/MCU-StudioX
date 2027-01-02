namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;
using StudioX.Application.Help;

public partial class HelpCenterView : UserControl
{
    private readonly HelpContentService content;
    private bool updating;
    private bool compact;
    public HelpArticle? SelectedArticle => ArticleList.SelectedItem as HelpArticle;

    public HelpCenterView(HelpContentService content)
    {
        this.content = content;
        InitializeComponent();
        CategoryPicker.ItemsSource = new[] { "全部主题" }.Concat(content.Categories).ToArray();
        CategoryPicker.SelectedIndex = 0;
        SizeChanged += (_, _) =>
        {
            var next = ActualWidth < 900;
            if (next != compact)
            {
                compact = next;
                SetCatalogVisible(!compact);
            }
            else
            {
                SetCatalogVisible(CatalogPanel.Visibility == Visibility.Visible);
            }
        };
        Open("quick-start");
    }

    public void Open(string id)
    {
        var article = content.Get(id);
        updating = true;
        SearchBox.Text = "";
        CategoryPicker.SelectedIndex = 0;
        updating = false;
        Refresh(article.Id);
    }

    public void Filter(string query, string? category = null)
    {
        updating = true;
        SearchBox.Text = query;
        CategoryPicker.SelectedItem = category ?? "全部主题";
        updating = false;
        Refresh();
    }

    private void Refresh(string? select = null)
    {
        if (updating || CategoryPicker is null || SearchBox is null || ArticleList is null)
        {
            return;
        }
        var results = content.Search(SearchBox.Text, CategoryPicker.SelectedIndex <= 0 ? null : CategoryPicker.SelectedItem as string);
        ArticleList.ItemsSource = results;
        ArticleList.SelectedItem = results.FirstOrDefault(article => article.Id == select) ?? results.FirstOrDefault();
        if (select != null && SelectedArticle != null)
        {
            ArticleList.ScrollIntoView(SelectedArticle);
        }
        ResultStatus.Text = results.Count == 0 ? "没有匹配的主题。可清除搜索，或用“编译”“串口”“插件”等关键词。"
            : $"{results.Count} / {content.Articles.Count} 篇主题 · 离线可用 · 可搜索正文和错误代码";
        if (results.Count == 0)
        {
            ShowEmpty();
        }
    }

    private void Article_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedArticle is not { } article)
        {
            return;
        }
        ArticleTitle.Text = article.Title;
        ShowBody(article.Markdown, article.Summary);
        CopyButton.IsEnabled = true;
        RelatedTopics.Children.Clear();
        foreach (var id in article.Related)
        {
            var next = content.Get(id);
            var button = new Button { Content = next.Title, Margin = new(0, 0, 8, 5) };
            button.Click += (_, _) => Open(next.Id);
            RelatedTopics.Children.Add(button);
        }
        if (compact)
        {
            SetCatalogVisible(false);
        }
    }

    private void ShowBody(string markdown, string summary)
    {
        // 摘要随正文滚动，避免小窗口大字号时固定栏挤掉阅读空间。
        ArticleBody.Document = HelpDocumentRenderer.Render(markdown, summary);
        if (ArticleBody.IsLoaded && ArticleBody.Template.FindName("PART_ContentHost", ArticleBody) is ScrollViewer viewport)

        {
            viewport.ScrollToTop();
        }
    }

    private void ShowEmpty()
    {
        ArticleTitle.Text = "没有找到相关帮助";
        ShowBody("## 搜索方法\n\n输入功能名称、菜单名称或日志中的关键字。多个词以空格分隔，例如 ESP-IDF XTENSA_GNU_CONFIG。\n\n点击“清除搜索”可恢复完整目录。",
            "请缩短关键词，或选择全部主题后再试。");
        RelatedTopics.Children.Clear();
        CopyButton.IsEnabled = false;
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => Refresh();
    private void Category_Changed(object sender, SelectionChangedEventArgs e) => Refresh();
    private void ClearSearch_Click(object sender, RoutedEventArgs e) => Open("quick-start");
    private void CatalogToggle_Click(object sender, RoutedEventArgs e) => SetCatalogVisible(CatalogPanel.Visibility != Visibility.Visible);
    private void SetCatalogVisible(bool visible)
    {
        // 双侧栏下只容得下一个面板。选择主题或再次点击目录即可返回正文。
        var catalogOnly = visible && ActualWidth < 600;
        CatalogPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        CatalogColumn.Width = catalogOnly ? new GridLength(1, GridUnitType.Star)
            : visible ? new GridLength(compact ? 210 : 246) : new GridLength(0);
        ArticlePanel.Visibility = catalogOnly ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumnSpan(CatalogPanel, catalogOnly ? 2 : 1);
    }
    private void CopyArticle_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedArticle is not { } article)
        {
            return;
        }
        try
        {
            Clipboard.SetText(article.Markdown);
            ResultStatus.Text = "已复制：“" + article.Title + "”。";
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            ResultStatus.Text = "剪贴板暂时不可用，请重试：" + error.Message;
        }
    }
}
