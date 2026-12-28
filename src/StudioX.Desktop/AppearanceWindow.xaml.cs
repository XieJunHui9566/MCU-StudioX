namespace StudioX.Desktop;

using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using StudioX.Application;
using StudioX.Foundation;

public partial class AppearanceWindow : Window
{
    private readonly WorkbenchService services;
    private readonly Action<WorkbenchStyle, BackgroundSettings, BitmapImage?> preview;
    private BitmapImage? committedImage;
    private BitmapImage? draftImage;
    private CancellationTokenSource? mediaOperation;
    private IReadOnlyList<AppearanceService.BackgroundCopy>? reviewedCopies;
    internal Task StorageTask { get; private set; } = Task.CompletedTask;
    private readonly List<ThemeDefinition> themes;
    private WorkbenchStyle committedStyle;
    private BackgroundSettings committedBackground;
    private BackgroundKind kind;
    private string? asset;
    private bool ready;
    private bool busy;
    private string? mediaError;
    public AppearanceWindow(WorkbenchService services, WorkbenchStyle style, BackgroundSettings background,
        Action<WorkbenchStyle, BackgroundSettings, BitmapImage?> preview, BitmapImage? currentImage = null)
    {
        this.services = services;
        this.preview = preview;
        draftImage = committedImage = currentImage;
        committedStyle = style;
        var theme = style.Theme;
        var editor = style.Editor;
        committedBackground = background;
        kind = background.Kind;
        asset = background.Asset;
        themes = [ThemeService.Dark, ThemeService.Light];
        // 内置主题每次读取都会创建新的颜色字典。保留当前实例，避免字号预览误判为换肤。
        var activeIndex = themes.FindIndex(t => t.Id == theme.Id);
        if (activeIndex >= 0)
        {
            themes[activeIndex] = theme;
        }
        else
        {
            themes.Add(theme);
        }
        InitializeComponent();
        ThemePicker.ItemsSource = themes;
        ThemePicker.SelectedItem = theme;
        // 此处只提供四个常用候选及当前字体，无须遍历和打开全机字体文件。
        FontPicker.ItemsSource = new[] { editor.FontFamily, "Cascadia Mono", "Cascadia Code", "Consolas", "JetBrains Mono" }
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(TextFontCatalog.IsTextFamily).ToArray();
        FontPicker.SelectedItem = editor.FontFamily;
        if (FontPicker.SelectedItem is null)
        {
            FontPicker.SelectedItem = "Consolas";
        }
        InterfaceSize.Minimum = TypographySettings.MinimumSize;
        InterfaceSize.Maximum = TypographySettings.MaximumSize;
        InterfaceSize.Value = style.Typography.FontSize;
        FontSizeSlider.Value = editor.FontSize;
        GlowCheck.IsChecked = editor.SoftGlow;
        GlowStrengthSlider.Value = editor.GlowStrength;
        OpacitySlider.Value = background.Opacity * 100;
        DimSlider.Value = background.Dim * 100;
        BlurSlider.Value = background.Blur;
        FitPicker.SelectedIndex = background.Fit == BackgroundFit.Fill ? 0 : 1;
        PauseCheck.IsChecked = background.PauseWhenInactive;
        OpaqueWorkCheck.IsChecked = background.OpaqueWorkSurfaces;
        UpdateMediaLabel();
        ready = true;
    }
    private BackgroundSettings Draft => new(1, kind, asset, OpacitySlider.Value / 100, DimSlider.Value / 100, BlurSlider.Value,
        FitPicker.SelectedIndex == 1 ? BackgroundFit.Fit : BackgroundFit.Fill, PauseCheck.IsChecked == true,
        OpaqueWorkCheck.IsChecked == true);
    private ThemeDefinition SelectedTheme => (ThemeDefinition)ThemePicker.SelectedItem;
    private WorkbenchStyle StyleDraft => new(SelectedTheme,
        committedStyle.Typography with
        {
            FontSize = InterfaceSize.Value
        }, EditorDraft);
    private EditorSettings EditorDraft => committedStyle.Editor with
    {
        FontFamily = FontPicker.SelectedItem as string ?? "Consolas",
        FontSize = FontSizeSlider.Value,
        SoftGlow = GlowCheck.IsChecked == true,
        GlowStrength = GlowStrengthSlider.Value
    };
    private void ResetInterfaceSize_Click(object sender, RoutedEventArgs e) =>
        InterfaceSize.Value = TypographySettings.DefaultSize;
    private void Settings_Changed(object sender, RoutedEventArgs e)
    {
        if (!ready || ThemePicker.SelectedItem is not ThemeDefinition)
        {
            return;
        }
        PreviewDraft();
    }
    private bool PreviewDraft()
    {
        try
        {
            preview(StyleDraft, Draft, draftImage);
            ErrorText.Text = mediaError ?? "";
            return mediaError is null;
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
            return false;
        }
    }
    public void ReportMediaError(string message)
    {
        mediaError = message;
        ErrorText.Text = message;
    }
    private void UpdateMediaLabel(string? name = null)
    {
        ShowStorageSummary("");
        MediaName.Text = name ?? (kind == BackgroundKind.None ? "未设置背景" : kind == BackgroundKind.Image ? "已保存的背景图片" : "已保存的背景视频");
        MediaDescription.Text = kind switch
        {
            BackgroundKind.Image => "图片 · 即时预览 · 已复制到用户资源目录",
            BackgroundKind.Video => "视频 · 静音循环 · 已复制到用户资源目录",
            _ => "默认使用纯色主题背景。"
        };
    }

    private void ShowStorageSummary(string message, IReadOnlyList<AppearanceService.BackgroundCopy>? copies = null)
    {
        reviewedCopies = copies;
        StorageSummary.Text = message;
        StorageSummary.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        // 保持检查按钮的位置，避免快速双击误触刚出现的删除操作。
        RemoveCopies.Visibility = KeepCopies.Visibility = copies is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ReviewCopies_Click(object sender, RoutedEventArgs e) => StorageTask = CheckStorageAsync(null);
    private void KeepCopies_Click(object sender, RoutedEventArgs e) => ShowStorageSummary("");
    private void RemoveCopies_Click(object sender, RoutedEventArgs e) => StorageTask = CheckStorageAsync(reviewedCopies);

    private async Task CheckStorageAsync(IReadOnlyList<AppearanceService.BackgroundCopy>? plan)
    {
        if (busy)
        {
            return;
        }
        using var operation = new CancellationTokenSource();
        mediaOperation = operation;
        SetBusy(true);
        ShowStorageSummary(plan is null ? "正在检查旧副本…" : "正在核对旧副本，可取消…");
        try
        {
            if (plan is null)
            {
                var files = await services.Appearance.ReviewUnusedAsync(committedBackground, Draft, operation.Token);
                if (files.Count == 0)
                {
                    ShowStorageSummary("没有可清理的旧背景副本。");
                }
                else
                {
                    ShowStorageSummary($"旧副本 {files.Count} 个，共 {Size(files.Sum(file => file.Bytes))}。保留已保存和预览中的背景。删除后无法恢复，请确认原文件仍在。", files);
                }
            }
            else
            {
                var removed = await services.Appearance.RemoveUnusedAsync(plan, committedBackground, Draft, operation.Token);
                ShowStorageSummary($"已删除 {plan.Count} 个旧背景副本，共 {Size(removed)}。");
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            ShowStorageSummary("已取消，未删除副本。");
        }
        catch (Exception error)
        {
            ShowStorageSummary("未完成清理。" + error.Message);
        }
        finally
        {
            mediaOperation = null;
            SetBusy(false);
            if (reviewedCopies != null)
            {
                RemoveCopies.BringIntoView();
            }
        }

        static string Size(long bytes) => bytes < 1024 * 1024 ? $"{Math.Ceiling(bytes / 1024d):0} KiB" : $"{bytes / 1048576d:0.#} MiB";
    }
    private async void ChooseImage_Click(object sender, RoutedEventArgs e) => await ChooseMediaAsync(BackgroundKind.Image);
    private async void ChooseVideo_Click(object sender, RoutedEventArgs e) => await ChooseMediaAsync(BackgroundKind.Video);
    private async Task ChooseMediaAsync(BackgroundKind selectedKind)
    {
        if (busy)
        {
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = selectedKind == BackgroundKind.Image ? "选择背景图片" : "选择背景视频",
            Filter = selectedKind == BackgroundKind.Image ? "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif" : "视频|*.mp4;*.m4v;*.wmv;*.mov"
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        SetBusy(true);
        var previousKind = kind;
        var previousAsset = asset;
        var previousImage = draftImage;
        var previousError = mediaError;
        using var operation = new CancellationTokenSource();
        mediaOperation = operation;
        MediaDescription.Text = "正在导入背景，可取消…";
        try
        {
            var imported = await services.Appearance.ImportAsync(dialog.FileName, selectedKind, operation.Token);
            var image = selectedKind == BackgroundKind.Image
                ? await MainWindow.LoadWallpaperAsync(services.Appearance, new(Kind: selectedKind, Asset: imported), operation.Token)
                : null;
            operation.Token.ThrowIfCancellationRequested();
            kind = selectedKind;
            asset = imported;
            draftImage = image;
            mediaError = null;
            if (!PreviewDraft())
            {
                kind = previousKind;
                asset = previousAsset;
                draftImage = previousImage;
                mediaError = previousError;
                UpdateMediaLabel();
                return;
            }
            UpdateMediaLabel(Path.GetFileName(dialog.FileName));
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            UpdateMediaLabel();
            MediaDescription.Text = "已取消导入，保留原背景。";
        }
        catch (Exception ex)
        {
            UpdateMediaLabel();
            ErrorText.Text = ex.Message;
        }
        finally
        {
            mediaOperation = null;
            SetBusy(false);
        }
    }
    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (busy)
        {
            return;
        }
        kind = BackgroundKind.None;
        asset = null;
        draftImage = null;
        mediaError = null;
        UpdateMediaLabel();
        PreviewDraft();
    }
    private async void ImportTheme_Click(object sender, RoutedEventArgs e)
    {
        if (busy)
        {
            return;
        }
        var dialog = new OpenFileDialog { Filter = "JSON 配色主题|*.json" };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        SetBusy(true);
        try
        {
            var theme = await JsonStore.ReadAsync<ThemeDefinition>(dialog.FileName);
            ThemeService.Validate(theme);
            if (theme.Id is "studiox.dark" or "studiox.light")
            {
                throw new StudioXException("THEME_RESERVED", "自定义主题需使用自己的 ID。");
            }
            themes.RemoveAll(t => t.Id == theme.Id);
            themes.Add(theme);
            ThemePicker.ItemsSource = null;
            ThemePicker.ItemsSource = themes;
            ThemePicker.SelectedItem = theme;
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }
    internal async Task<bool> CommitAsync()
    {
        if (busy || !PreviewDraft())
        {
            return false;
        }
        SetBusy(true);
        var style = StyleDraft;
        var background = Draft;
        try
        {
            if (background != committedBackground)
            {
                await services.Appearance.SaveAsync(background);
            }
            try
            {
                if (style.Theme == committedStyle.Theme && style.Editor == committedStyle.Editor)
                {
                    // 单独调界面字号时，不重写配色、壁纸或代码字体文件。
                    if (style.Typography != committedStyle.Typography)
                    {
                        await services.Typography.SaveAsync(style.Typography);
                    }
                }
                else
                {
                    await services.WorkbenchStyle.SaveAsync(style);
                }
            }
            catch (Exception error)
            {
                if (background != committedBackground)
                {
                    try
                    {
                        await services.Appearance.SaveAsync(committedBackground);
                    }
                    catch (Exception rollback)
                    {
                        throw new AggregateException("外观保存和背景恢复均失败。", error, rollback);
                    }
                }
                throw;
            }
            committedStyle = style;
            if (committedBackground != background)
            {
                ShowStorageSummary("");
            }
            committedBackground = background;
            committedImage = draftImage;
            ErrorText.Text = "已保存。";
            return true;
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
            return false;
        }
        finally
        {
            SetBusy(false);
        }
    }
    private void SetBusy(bool value)
    {
        busy = value;
        ApplyButton.IsEnabled = SaveButton.IsEnabled = SettingsContent.IsEnabled = !value;
    }
    private async void Apply_Click(object sender, RoutedEventArgs e) => await CommitAsync();
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (await CommitAsync())
        {
            Close();
        }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        mediaOperation?.Cancel();
        if (!busy)
        {
            Close();
        }
    }
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (busy)
        {
            mediaOperation?.Cancel();
            e.Cancel = true;
            return;
        }
        try
        {
            preview(committedStyle, committedBackground, committedImage);
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
        }
    }
}
