namespace StudioX.Desktop;

using System.Windows.Media;
using System.Windows.Media.Imaging;
using StudioX.Foundation;

internal static class ProjectMarkdown
{
    // 先在相对路径上折叠上级目录，再用工程文件服务相同的边界检查逐层排除链接。
    internal static (string Path, string Anchor) Resolve(string root, string document, string target)
    {
        var parts = target.Trim().Split('#', 2);
        var path = Uri.UnescapeDataString(parts[0]);
        var anchor = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : "";
        if (path.Length == 0)
        {
            path = Path.GetFileName(document);
        }
        if (path.Contains('\\') || path.StartsWith('/') || path.Contains(':') || Path.IsPathRooted(document))

        {
            throw new StudioXException("MARKDOWN_LINK", "只支持工程内的相对路径。");
        }
        var segments = document.Split('/').SkipLast(1).ToList();
        foreach (var part in path.Split('/'))
        {
            if (part == ".")
            {
                continue;
            }
            if (part == ".." && segments.Count > 0)
            {
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            PathBoundary.ValidateFileName(part);
            segments.Add(part);
        }
        if (segments.Any(segment => segment.ToLowerInvariant() is ".git" or ".studiox" or ".build"))

        {
            throw new StudioXException("MARKDOWN_LINK", "文档链接不能访问工程内部管理目录。");
        }
        var relative = string.Join('/', segments);
        PathBoundary.Resolve(root, relative);
        return (relative, anchor);
    }
}

/// <summary>只用文件流读取工程内的小型位图，不向 WPF 图像控件传入文件名或网络地址。</summary>
internal sealed class MarkdownImages(string root, string document, Action<string> diagnostic)
{
    private readonly Dictionary<string, ImageSource?> images = new(StringComparer.OrdinalIgnoreCase);
    private long remaining = 12 * 1024 * 1024;
    private long pixels = 12_000_000;

    internal ImageSource? Load(string target)
    {
        if (images.TryGetValue(target, out var cached))
        {
            return cached;
        }
        if (images.Count >= 24 || string.IsNullOrEmpty(root) || target.Contains(':'))
        {
            return null;
        }
        images[target] = null;
        try
        {
            var (relative, _) = ProjectMarkdown.Resolve(root, document, target);
            if (Path.GetExtension(relative).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp"))

            {
                return null;
            }
            using var stream = File.OpenRead(PathBoundary.Resolve(root, relative));
            if (stream.Length > remaining || stream.Length > 6 * 1024 * 1024)
            {
                return null;
            }
            remaining -= stream.Length;
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            var size = (long)frame.PixelWidth * frame.PixelHeight;
            if (size > pixels || frame.PixelWidth > 8192 || frame.PixelHeight > 8192)
            {
                return null;
            }
            pixels -= size;
            stream.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = Math.Min(1440, frame.PixelWidth);
            image.EndInit();
            image.Freeze();
            return images[target] = image;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            diagnostic($"Markdown 图片读取失败 {target}：{error}");
            return null;
        }
    }
}
