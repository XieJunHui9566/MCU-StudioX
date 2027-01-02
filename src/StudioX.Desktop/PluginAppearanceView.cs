namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using StudioX.Application;
using StudioX.Extensions.Abstractions;

/// <summary>宿主渲染外观目录、已安装字体和本地预览；点击应用后才保存全局偏好。</summary>
internal sealed class PluginAppearanceView : UserControl
{
    private readonly Func<WorkbenchStyle> current;
    private readonly Func<WorkbenchStyle, Task> apply;
    private readonly Action<string> diagnostic;
    private readonly Func<ThemeDefinition, Task<byte[]?>> loadArtwork;
    private string? previewAsset;
    private Task<ImageSource>? previewImage;
    private int artworkPreviewGeneration;
    private readonly ComboBox themePicker = new() { Name = "AppearanceTheme" };
    private readonly ComboBox uiFont = new() { Name = "AppearanceUiFont", IsTextSearchEnabled = true };
    private readonly ComboBox codeFont = new() { Name = "AppearanceCodeFont", IsTextSearchEnabled = true };
    private readonly Slider uiSize = new() { Name = "AppearanceUiSize", Minimum = TypographySettings.MinimumSize, Maximum = TypographySettings.MaximumSize, TickFrequency = 1, IsSnapToTickEnabled = true };
    private readonly Slider codeSize = new() { Name = "AppearanceCodeSize", Minimum = 10, Maximum = 28, TickFrequency = 1, IsSnapToTickEnabled = true };
    private readonly CheckBox bold = new() { Name = "AppearanceBold", Content = "粗体", Margin = new Thickness(0, 4, 18, 4) };
    private readonly CheckBox italic = new() { Name = "AppearanceItalic", Content = "斜体", Margin = new Thickness(0, 4, 0, 4) };
    private readonly StackPanel artworkControls = new();
    private readonly CheckBox showArtwork = new() { Name = "AppearanceIllustration", Content = new TextBlock { Text = "显示氛围背景", TextWrapping = TextWrapping.Wrap }, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Slider artworkOpacity = new() { Name = "AppearanceIllustrationOpacity", Minimum = 0, Maximum = 100, Value = 75, TickFrequency = 5, IsSnapToTickEnabled = true };
    private readonly Image sampleArtwork = new() { Name = "AppearanceArtworkPreview", Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
    private readonly Border sampleVeil = new() { IsHitTestVisible = false };
    private readonly Border sample = new() { CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock sampleUi = new() { Text = "MCU StudioX · 工程 / 编辑 / 调试", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock sampleCode = new() { Text = "/* 外观预览 · 字体与配色 */\n#include <stdint.h>\n\nint main(void)\n{\n    return 0;\n}", Margin = new Thickness(0, 14, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly WrapPanel swatches = new() { Margin = new Thickness(0, 14, 0, 0) };
    private readonly TextBlock status = new() { Name = "AppearanceStatus", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private bool ready;

    internal Task PendingApply { get; private set; } = Task.CompletedTask;
    internal Task PendingArtworkPreview { get; private set; } = Task.CompletedTask;
    internal Task PendingFonts { get; private set; } = Task.CompletedTask;

    public PluginAppearanceView(PluginAppearanceDefinition catalog, Func<WorkbenchStyle> current,
        Func<WorkbenchStyle, Task> apply, Action<string> diagnostic, Func<ThemeDefinition, Task<byte[]?>> loadArtwork)
    {
        this.current = current;
        this.apply = apply;
        this.diagnostic = diagnostic;
        this.loadArtwork = loadArtwork;
        var selected = current();
        themePicker.ItemsSource = catalog.Themes.Select(StudioX.Application.Plugins.PluginAppearanceCatalog.ToTheme)
            .Concat(new[] { selected.Theme, ThemeService.Dark, ThemeService.Light })
            .DistinctBy(theme => theme.Id).ToArray();
        uiFont.ItemsSource = new[] { TextFontCatalog.Recover(selected.Typography).FontFamily };
        codeFont.ItemsSource = new[] { selected.Editor.FontFamily, "Cascadia Mono", "Cascadia Code", "Consolas", "JetBrains Mono" }
            .Where(TextFontCatalog.IsTextFamily)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var body = new Grid { MaxWidth = 1160, Margin = new Thickness(0, 12, 0, 0) };
        var fieldsColumn = new ColumnDefinition();
        body.ColumnDefinitions.Add(fieldsColumn);
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var fields = new StackPanel();
        fields.Children.Add(Field("颜色主题", themePicker, nameof(ThemeDefinition.DisplayName)));
        artworkControls.Children.Add(showArtwork);
        artworkControls.Children.Add(SizeField("氛围强度", artworkOpacity, "%"));
        fields.Children.Add(artworkControls);
        fields.Children.Add(Separator());
        fields.Children.Add(Field("界面字体", uiFont));
        fields.Children.Add(SizeField("界面字号", uiSize));
        fields.Children.Add(Separator());
        fields.Children.Add(Field("代码字体", codeFont));
        fields.Children.Add(SizeField("代码字号", codeSize));
        var styles = new WrapPanel();
        styles.Children.Add(bold);
        styles.Children.Add(italic);
        fields.Children.Add(styles);
        body.Children.Add(fields);

        var preview = new StackPanel();
        preview.Children.Add(Label("实时预览", true));
        var sampleContent = new StackPanel { Margin = new Thickness(16) };
        sampleContent.Children.Add(sampleUi);
        sampleContent.Children.Add(sampleCode);
        sampleContent.Children.Add(swatches);
        var sampleLayers = new Grid { MinHeight = 250, ClipToBounds = true };
        // 插画只跟随预览区尺寸，避免原图的纵横比撑高布局并把操作区推到视口外。
        var imageLayer = new Canvas { IsHitTestVisible = false };
        sampleArtwork.SetBinding(WidthProperty, new Binding(nameof(ActualWidth)) { Source = imageLayer });
        sampleArtwork.SetBinding(HeightProperty, new Binding(nameof(ActualHeight)) { Source = imageLayer });
        imageLayer.Children.Add(sampleArtwork);
        sampleLayers.Children.Add(imageLayer);
        sampleLayers.Children.Add(sampleVeil);
        sampleLayers.Children.Add(sampleContent);
        sample.Child = sampleLayers;
        preview.Children.Add(sample);
        var actions = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        var save = new Button { Name = "AppearanceApply", Content = "应用外观", Margin = new Thickness(0, 0, 10, 6) };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        save.Click += async (_, _) =>
        {
            PendingApply = SaveAsync();
            await PendingApply;
        };
        var reset = new Button { Name = "AppearanceReset", Content = "恢复默认", ToolTip = "预览默认配色与字体", Margin = new Thickness(0, 0, 10, 6) };
        reset.Click += (_, _) => Load(new(ThemeService.Dark, new(), new()));
        var reload = new Button { Name = "AppearanceReload", Content = "还原更改", ToolTip = "放弃本页未应用的更改，读取当前外观", Margin = new Thickness(0, 0, 0, 6) };
        reload.Click += (_, _) => Load(current());
        actions.Children.Add(save);
        actions.Children.Add(reset);
        actions.Children.Add(reload);
        preview.Children.Add(actions);
        status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        status.SetResourceReference(TextBlock.FontSizeProperty, "WorkbenchDetailSize");
        preview.Children.Add(status);
        body.Children.Add(preview);
        // 以插件实际获得的宽度决定预览位置，窄栏只使用宿主的纵向滚动。
        body.SizeChanged += (_, _) =>
        {
            var stacked = body.ActualWidth < 50 * FontSize;
            fieldsColumn.Width = new GridLength(stacked ? 0 : 4, GridUnitType.Star);
            body.ColumnDefinitions[1].Width = new GridLength(5, GridUnitType.Star);
            Grid.SetColumn(fields, stacked ? 1 : 0);
            Grid.SetColumn(preview, 1);
            Grid.SetRow(preview, stacked ? 1 : 0);
            preview.Margin = stacked ? new Thickness(0, 16, 0, 0) : new Thickness(24, 0, 0, 0);
        };
        Content = body;
        themePicker.SelectionChanged += (_, _) =>
        {
            if (ready && themePicker.SelectedItem is ThemeDefinition theme)
            {
                LoadArtworkControls(theme);
            }
            Preview();
        };
        uiFont.SelectionChanged += (_, _) => Preview();
        codeFont.SelectionChanged += (_, _) => Preview();
        uiSize.ValueChanged += (_, _) => Preview();
        codeSize.ValueChanged += (_, _) => Preview();
        bold.Checked += (_, _) => Preview();
        bold.Unchecked += (_, _) => Preview();
        italic.Checked += (_, _) => Preview();
        italic.Unchecked += (_, _) => Preview();
        showArtwork.Checked += (_, _) => Preview();
        showArtwork.Unchecked += (_, _) => Preview();
        artworkOpacity.ValueChanged += (_, _) => Preview();
        // 插件在欢迎页就会装配。仅实际打开外观页时才枚举字体、解码预览。
        IsVisibleChanged += OnVisibilityChanged;
        Load(selected);
    }

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (!IsVisible)
        {
            artworkPreviewGeneration++;
            sampleArtwork.Source = null;
            previewImage = null;
            return;
        }
        if (!fontsRequested)
        {
            fontsRequested = true;
            PendingFonts = AppendFontsAsync();
        }
        if (ready)
        {
            PendingArtworkPreview = PreviewArtworkAsync(Draft.Theme, ++artworkPreviewGeneration);
        }
    }

    private bool fontsRequested;
    private async Task AppendFontsAsync()
    {
        try
        {
            var fonts = await TextFontCatalog.ListAsync();
            // 枚举期间用户仍可选常用项，合并时保留最新选择和未保存的草稿。
            ready = false;
            foreach (var picker in new[] { uiFont, codeFont })
            {
                var family = picker.SelectedItem;
                picker.ItemsSource = ((string[])picker.ItemsSource).Concat(fonts).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                picker.SelectedItem = family;
            }
        }
        catch (Exception error)
        {
            diagnostic(error.ToString());
            status.Text = "系统字体读取失败，仍可使用常用字体。";
        }
        finally
        {
            ready = true;
        }
    }

    private void Load(WorkbenchStyle style)
    {
        ready = false;
        style = style with
        {
            Typography = TextFontCatalog.Recover(style.Typography),
            Editor = TextFontCatalog.Recover(style.Editor)
        };
        var themes = ((ThemeDefinition[])themePicker.ItemsSource).ToList();
        if (themes.All(theme => theme.Id != style.Theme.Id))
        {
            themes.Add(style.Theme);
        }
        themePicker.ItemsSource = themes.ToArray();
        themePicker.SelectedItem = themes.First(theme => theme.Id == style.Theme.Id);
        SelectFont(uiFont, style.Typography.FontFamily);
        SelectFont(codeFont, style.Editor.FontFamily);
        uiSize.Value = style.Typography.FontSize;
        codeSize.Value = style.Editor.FontSize;
        bold.IsChecked = style.Editor.Bold;
        italic.IsChecked = style.Editor.Italic;
        LoadArtworkControls(style.Theme);
        ready = true;
        Preview();
    }

    private static void SelectFont(ComboBox picker, string family)
    {
        TextFontCatalog.Validate(family);
        var fonts = ((string[])picker.ItemsSource).ToList();
        if (!fonts.Contains(family, StringComparer.OrdinalIgnoreCase))
        {
            fonts.Insert(0, family);
            picker.ItemsSource = fonts.ToArray();
        }
        picker.SelectedItem = fonts.First(font => font.Equals(family, StringComparison.OrdinalIgnoreCase));
    }

    private void LoadArtworkControls(ThemeDefinition theme)
    {
        var available = ((ThemeDefinition)themePicker.SelectedItem).Artwork is not null;
        artworkControls.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        showArtwork.IsEnabled = available;
        showArtwork.IsChecked = available && theme.Artwork is not null;
        artworkOpacity.IsEnabled = available;
        artworkOpacity.Value = (theme.Artwork?.Opacity ?? ((ThemeDefinition)themePicker.SelectedItem).Artwork?.Opacity ?? .75) * 100;
    }

    private WorkbenchStyle Draft => new(((ThemeDefinition)themePicker.SelectedItem) with
    {
        Artwork = showArtwork.IsChecked == true && ((ThemeDefinition)themePicker.SelectedItem).Artwork is { } artwork
                ? artwork with
                {
                    Opacity = artworkOpacity.Value / 100
                } : null
    },
        new(1, (string)uiFont.SelectedItem, uiSize.Value), current().Editor with
        {
            FontFamily = (string)codeFont.SelectedItem,
            FontSize = codeSize.Value,
            Bold = bold.IsChecked == true,
            Italic = italic.IsChecked == true
        });

    private void Preview()
    {
        if (!ready)
        {
            return;
        }
        var draft = Draft;
        Brush Color(string key) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(draft.Theme.Colors[key]));
        sample.Background = Color("Background");
        var baseColor = ((SolidColorBrush)Color("Background")).Color;
        sampleVeil.Background = new LinearGradientBrush(new GradientStopCollection
        {
            new(System.Windows.Media.Color.FromArgb(240, baseColor.R, baseColor.G, baseColor.B), 0),
            new(System.Windows.Media.Color.FromArgb(210, baseColor.R, baseColor.G, baseColor.B), .45),
            new(System.Windows.Media.Color.FromArgb(30, baseColor.R, baseColor.G, baseColor.B), 1)
        }, new Point(0, .5), new Point(1, .5));
        sample.BorderBrush = Color("Border");
        sampleUi.Foreground = Color("Text");
        sampleUi.FontFamily = TextFontCatalog.InterfaceFont(draft.Typography.FontFamily);
        sampleUi.FontSize = draft.Typography.FontSize;
        sampleCode.Foreground = Color("Accent");
        sampleCode.FontFamily = new FontFamily(draft.Editor.FontFamily + ", Consolas");
        sampleCode.FontSize = draft.Editor.FontSize;
        sampleCode.FontWeight = draft.Editor.Bold ? FontWeights.Bold : FontWeights.Normal;
        sampleCode.FontStyle = draft.Editor.Italic ? FontStyles.Italic : FontStyles.Normal;
        swatches.Children.Clear();
        foreach (var key in new[] { "Surface", "Panel", "Border", "Text", "Muted", "Accent" })
        {
            swatches.Children.Add(new Border { Background = Color(key), Width = 40, Height = 8, Margin = new Thickness(0, 0, 6, 0), CornerRadius = new CornerRadius(3), ToolTip = draft.Theme.Colors[key] });
        }
        var saved = current();
        status.Text = draft.Theme.Id == saved.Theme.Id && draft.Theme.Artwork == saved.Theme.Artwork &&
            draft.Typography == saved.Typography && draft.Editor == saved.Editor ? "当前外观" : "预览未保存";
        if (IsVisible)
        {
            PendingArtworkPreview = PreviewArtworkAsync(draft.Theme, ++artworkPreviewGeneration);
        }
    }

    private async Task PreviewArtworkAsync(ThemeDefinition theme, int generation)
    {
        if (theme.Artwork is null || theme.Artwork.Opacity == 0)
        {
            sampleArtwork.Source = null;
            previewImage = null;
            return;
        }
        try
        {
            // 连续拖动强度或字号时复用同一次读取和解码，只保留当前预览。
            if (previewAsset != theme.Artwork.Asset || previewImage is null || previewImage.IsFaulted || previewImage.IsCanceled)
            {
                sampleArtwork.Source = null;
                previewAsset = theme.Artwork.Asset;
                previewImage = DecodePreviewAsync(theme);
            }
            var image = await previewImage;
            if (generation == artworkPreviewGeneration)
            {
                sampleArtwork.Source = image;
                sampleArtwork.Opacity = theme.Artwork.Opacity;
            }
        }
        catch (Exception error)
        {
            if (generation == artworkPreviewGeneration)
            {
                diagnostic(error.ToString());
                status.Text = "氛围预览失败：" + error.Message;
            }
        }
    }

    private async Task<ImageSource> DecodePreviewAsync(ThemeDefinition theme)
    {
        var bytes = await loadArtwork(theme) ?? throw new InvalidDataException("主题没有可用插画。");
        return await Task.Run(() => MainWindow.DecodeThemeArtwork(bytes, 1024));
    }

    private async Task SaveAsync()
    {
        if (!IsEnabled)
        {
            return;
        }
        var draft = Draft;
        IsEnabled = false;
        try
        {
            await apply(draft);
            status.Text = "配色与字体已保存";
        }
        catch (Exception error)
        {
            status.Text = "应用失败：" + error.Message;
            diagnostic(error.ToString());
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private static Border Separator()
    {
        var line = new Border { Height = 1, Margin = new Thickness(0, 12, 0, 12) };
        line.SetResourceReference(Border.BackgroundProperty, "Border");
        return line;
    }

    private static StackPanel Field(string text, ComboBox input, string? path = null)
    {
        AutomationProperties.SetName(input, text);
        if (path is not null)
        {
            TextSearch.SetTextPath(input, path);
        }
        var value = new FrameworkElementFactory(typeof(TextBlock));
        value.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        value.SetBinding(TextBlock.TextProperty, path is null ? new Binding() : new Binding(path));
        input.ItemTemplate = new DataTemplate { VisualTree = value };
        input.Margin = new Thickness(0, 6, 0, 0);
        var group = new StackPanel();
        group.Children.Add(Label(text, true));
        group.Children.Add(input);
        return group;
    }

    private static StackPanel SizeField(string text, Slider slider, string unit = "px")
    {
        AutomationProperties.SetName(slider, text);
        var caption = Label($"{text} · {slider.Value:0} {unit}");
        slider.ValueChanged += (_, _) => caption.Text = $"{text} · {slider.Value:0} {unit}";
        var group = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        group.Children.Add(caption);
        group.Children.Add(slider);
        return group;
    }

    private static TextBlock Label(string text, bool heading = false)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        return label;
    }
}
