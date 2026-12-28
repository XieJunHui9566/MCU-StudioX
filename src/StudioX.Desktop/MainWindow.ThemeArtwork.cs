namespace StudioX.Desktop;

using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using StudioX.Application;
using StudioX.Foundation;

public partial class MainWindow
{
    private string? loadedThemeArtwork;

    internal static BitmapImage DecodeThemeArtwork(byte[] bytes, int limit = 2560)
    {
        using var source = new MemoryStream(bytes, false);
        return DecodeWallpaper(source, limit);
    }

    internal static BitmapImage DecodeWallpaper(Stream source, int limit = 2560)
    {
        // 先读尺寸。窄长图片若总按宽度缩放到 2560，可能放大数千倍并耗尽内存。
        var frame = BitmapDecoder.Create(source, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        if (width <= 0 || height <= 0 || (long)width * height > 64_000_000)

        {
            throw new InvalidDataException("背景图片尺寸无效或超过 6400 万像素，请缩小后重试。");
        }
        source.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (Math.Max(width, height) > limit)
        {
            // 对极端长宽比也至少保留一个像素。
            image.DecodePixelWidth = Math.Max(1, (int)Math.Round((double)width * limit / Math.Max(width, height)));
            image.DecodePixelHeight = Math.Max(1, (int)Math.Round((double)height * limit / Math.Max(width, height)));
        }
        image.StreamSource = source;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private void ApplyThemeArtwork(ThemeDefinition theme, BitmapImage? prepared)
    {
        var artwork = theme.Artwork;
        if (artwork is null)
        {
            ThemeArtworkImage.Source = null;
            loadedThemeArtwork = null;
            ThemeArtworkImage.Visibility = Visibility.Collapsed;
            return;
        }
        try
        {
            if (loadedThemeArtwork != artwork.Asset)
            {
                ThemeArtworkImage.Source = prepared ?? DecodeThemeArtwork(services.Themes.Artwork.Read(artwork));
                loadedThemeArtwork = artwork.Asset;
            }
            ThemeArtworkImage.Visibility = artwork.Opacity > 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshThemeArtworkOpacity();
        }
        catch (Exception error) when (IsArtworkError(error))
        {
            ThemeArtworkImage.Source = null;
            loadedThemeArtwork = null;
            ThemeArtworkImage.Visibility = Visibility.Collapsed;
            Log("氛围背景加载失败，保留配色：" + error);
        }
    }

    private static bool IsArtworkError(Exception error) => error is IOException or InvalidDataException or
        NotSupportedException or ArgumentException or InvalidOperationException or StudioXException or FormatException;

    private void RefreshThemeArtworkOpacity()
    {
        // 视频仍由原背景层持有，插画仅淡化叠加，不重设媒体 Source 或播放位置。
        ThemeArtworkImage.Opacity = (currentTheme.Artwork?.Opacity ?? 0) *
            (backgroundSettings.Kind == BackgroundKind.None ? 1 : .3);
    }
}
