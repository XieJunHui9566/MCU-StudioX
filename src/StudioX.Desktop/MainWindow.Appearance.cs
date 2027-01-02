namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using StudioX.Application;

public partial class MainWindow
{
    private TypographySettings typographySettings = new();
    private BackgroundSettings backgroundSettings = new();
    private WorkbenchStyle CurrentStyle => new(currentTheme, typographySettings, editorSettings);

    private void ApplyTypography(TypographySettings settings)
    {
        TypographyService.Validate(settings);
        typographySettings = TextFontCatalog.Recover(settings);
        var resources = System.Windows.Application.Current.Resources;
        var size = typographySettings.FontSize;
        resources["WorkbenchFontFamily"] = TextFontCatalog.InterfaceFont(typographySettings.FontFamily);
        resources["WorkbenchFontSize"] = size;
        resources["WorkbenchCaptionSize"] = Math.Max(11, size - 2);
        var detailSize = Math.Max(11, size - 1);
        resources["WorkbenchDetailSize"] = detailSize;
        GeneralDebugTools.FitAddressColumns(detailSize);
        Mon51Tools.SourceTools.FitAddressColumns(detailSize);
        resources["WorkbenchHeadingSize"] = size + 3;
        FitWorkbenchPanes();
        FitProjectForms();
        // 关闭的主菜单由独立的 Popup 承载，不能依赖主窗口沿可视树传播字号变化。
        MainMenuItems.Resources["WorkbenchFontFamily"] = resources["WorkbenchFontFamily"];
        MainMenuItems.Resources["WorkbenchFontSize"] = size;
        FitToolbar();
        if (Status.Text.StartsWith("界面字号 ", StringComparison.Ordinal))

        {
            Status.Text = $"界面字号 {size:0.#} px";
        }
        InterfaceSizeMenu.Header = $"界面字号（{size:0.#} px）";
        InterfaceLarger.IsEnabled = size < TypographySettings.MaximumSize;
        InterfaceSmaller.IsEnabled = size > TypographySettings.MinimumSize;
        InterfaceDefault.IsEnabled = size != TypographySettings.DefaultSize;
    }

    private void PreviewAppearance(WorkbenchStyle style, BackgroundSettings background, BitmapImage? image)
    {
        if (currentTheme != style.Theme)
        {
            ApplyTheme(style.Theme);
        }
        if (backgroundSettings != background)
        {
            ApplyBackground(background, image);
        }
        if (typographySettings != style.Typography)
        {
            ApplyTypography(style.Typography);
        }
        if (editorSettings != style.Editor)
        {
            ApplyEditorSettings(style.Editor);
        }
    }

    private void LogFontDiagnostics()
    {
        foreach (var message in TextFontCatalog.TakeDiagnostics())
        {
            Log(message);
        }
    }

    private string? loadedMediaPath;
    private bool videoReady;
    private Action<string>? mediaFailure;
    private async void Appearance_Click(object sender, RoutedEventArgs e)
    {
        if (closing || !pendingOperation.IsCompleted)
        {
            Status.Text = "请等待当前操作完成。";
            return;
        }
        await pendingZoomSave;
        if (closing)
        {
            return;
        }
        var dialog = new AppearanceWindow(services, CurrentStyle, backgroundSettings, PreviewAppearance, BackgroundImage.Source as BitmapImage)
        {
            Owner = this
        };
        LogFontDiagnostics();
        mediaFailure = dialog.ReportMediaError;
        dialog.Activated += (_, _) => UpdateVideoPlayback();
        dialog.Deactivated += (_, _) => UpdateVideoPlayback();
        try
        {
            dialog.ShowDialog();
        }
        finally
        {
            mediaFailure = null;
        }
        UpdateVideoPlayback();
    }
    internal static Task<BitmapImage> LoadWallpaperAsync(AppearanceService appearance, BackgroundSettings settings,
        CancellationToken token) => Task.Run(() => ReadWallpaper(appearance.Resolve(settings)!), token);

    private static BitmapImage ReadWallpaper(string path)
    {
        using var source = System.IO.File.OpenRead(path);
        return DecodeWallpaper(source);
    }

    public void ApplyBackground(BackgroundSettings settings) => ApplyBackground(settings, null);

    private void ApplyBackground(BackgroundSettings settings, BitmapImage? prepared)
    {
        AppearanceService.Validate(settings);
        var changed = backgroundSettings.Asset != settings.Asset || backgroundSettings.Kind != settings.Kind;
        var refreshSurfaces = changed || backgroundSettings.OpaqueWorkSurfaces != settings.OpaqueWorkSurfaces;
        if (changed)
        {
            var path = services.Appearance.Resolve(settings);
            var decodedImage = settings.Kind == BackgroundKind.Image ? prepared ?? ReadWallpaper(path!) : null;
            BackgroundVideo.Close();
            BackgroundVideo.Source = null;
            BackgroundImage.Source = null;
            videoReady = false;
            BackgroundImage.Visibility = Visibility.Collapsed;
            BackgroundVideo.Visibility = Visibility.Collapsed;
            if (settings.Kind == BackgroundKind.Image && path is not null)
            {
                // OnLoad 释放图片文件句柄，避免设置对话框关闭后仍锁住本地文件。
                BackgroundImage.Source = decodedImage;
                BackgroundImage.Visibility = Visibility.Visible;
            }
            else if (settings.Kind == BackgroundKind.Video && path is not null)
            {
                BackgroundVideo.Visibility = Visibility.Visible;
                BackgroundVideo.Source = new Uri(path);
                // 先打开媒体以触发 MediaOpened，再根据窗口激活状态控制播放。
                BackgroundVideo.Play();
            }
            loadedMediaPath = path;
        }
        var blurChanged = settings.Blur != backgroundSettings.Blur;
        var playbackChanged = changed || settings.PauseWhenInactive != backgroundSettings.PauseWhenInactive;
        backgroundSettings = settings;
        BackgroundLayer.Visibility = settings.Kind == BackgroundKind.None ? Visibility.Collapsed : Visibility.Visible;
        MediaLayer.Opacity = settings.Opacity;
        BackgroundDim.Opacity = settings.Dim;
        if (blurChanged)

        {
            MediaLayer.Effect = settings.Blur > 0 ? new BlurEffect { Radius = settings.Blur, RenderingBias = RenderingBias.Performance } : null;
        }
        BackgroundImage.Stretch = BackgroundVideo.Stretch = settings.Fit == BackgroundFit.Fill ? Stretch.UniformToFill : Stretch.Uniform;
        if (refreshSurfaces)
        {
            RefreshSurfaceBrushes();
        }
        if (playbackChanged)
        {
            UpdateVideoPlayback();
        }
    }
    private void RefreshSurfaceBrushes()
    {
        var media = backgroundSettings.Kind != BackgroundKind.None;
        var illustrated = ThemeArtworkImage.Visibility == Visibility.Visible;
        var transparentWork = media ? !backgroundSettings.OpaqueWorkSurfaces : illustrated;
        RefreshThemeArtworkOpacity();
        Set("ChromeSurface", "Surface", media ? (byte)240 : (byte)255);
        Set("ToolSurface", "Surface", transparentWork ? (byte)195 : (byte)255);
        // 无视频时插画使用更实的编辑背景，避免角色亮部降低代码对比度。
        Set("EditorSurface", "Background", transparentWork ? (media ? (byte)100 : (byte)170) : (byte)255);
        Set("HoverSurface", "Panel", media ? (byte)205 : (byte)255);
        // 侧栏与输出使用介于编辑器和外框之间的底色。选区只叠加一层强调色，沿用正文前景。
        var canvas = (Color)ColorConverter.ConvertFromString(currentTheme.Colors["Background"]);
        var surface = (Color)ColorConverter.ConvertFromString(currentTheme.Colors["Surface"]);
        var accent = (Color)ColorConverter.ConvertFromString(currentTheme.Colors["Accent"]);
        var dark = canvas.R + canvas.G + canvas.B < 420;
        var weight = dark ? .48 : .12;
        byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * weight);
        UpdateBrush("PaneSurface", Color.FromArgb(transparentWork ? (byte)195 : (byte)255,
            Mix(canvas.R, surface.R), Mix(canvas.G, surface.G), Mix(canvas.B, surface.B)));
        accent.A = dark ? (byte)63 : (byte)42;
        UpdateBrush("SelectionSurface", accent);

        void Set(string key, string source, byte alpha)
        {
            var color = (Color)ColorConverter.ConvertFromString(currentTheme.Colors[source]);
            color.A = alpha;
            UpdateBrush(key, color);
        }

        static void UpdateBrush(string key, Color color)
        {
            var resources = System.Windows.Application.Current.Resources;
            if (resources[key] is not SolidColorBrush existing || existing.Color != color)

            {
                resources[key] = new SolidColorBrush(color);
            }
        }
    }
    private void UpdateVideoPlayback()
    {
        if (BackgroundVideo is null || backgroundSettings.Kind != BackgroundKind.Video || !videoReady)
        {
            return;
        }
        var applicationActive = IsActive || OwnedWindows.OfType<Window>().Any(window => window.IsActive);
        if (WindowState == WindowState.Minimized || (backgroundSettings.PauseWhenInactive && !applicationActive))
        {
            BackgroundVideo.Pause();
        }
        else
        {
            BackgroundVideo.Play();
        }
    }
    private void Window_StateChanged(object? sender, EventArgs e) => UpdateVideoPlayback();
    private void Window_Activated(object? sender, EventArgs e) => UpdateVideoPlayback();
    private void Window_Deactivated(object? sender, EventArgs e) => UpdateVideoPlayback();
    private void BackgroundVideo_MediaOpened(object sender, RoutedEventArgs e)
    {
        videoReady = true;
        UpdateVideoPlayback();
    }
    private void BackgroundVideo_MediaEnded(object sender, RoutedEventArgs e)
    {
        BackgroundVideo.Position = TimeSpan.Zero;
        UpdateVideoPlayback();
    }
    private void BackgroundVideo_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (backgroundSettings.Kind != BackgroundKind.Video)
        {
            return;
        }
        videoReady = false;
        BackgroundVideo.Close();
        Status.Text = "背景视频无法播放，请在外观设置中更换视频（推荐 H.264 MP4）。";
        Log("背景视频：" + e.ErrorException);
        mediaFailure?.Invoke(Status.Text);
    }
}
