using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using StudioX.Desktop;

internal static class IconDrawingChecks
{
    public static void Run(string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("需要全新的隔离目录。");
        }
        Directory.CreateDirectory(output);
        var app = new System.Windows.Application();
        app.Resources["Background"] = Brushes.Black;
        var icons = new[] { "play", "debug", "search", "settings", "plus", "unknown" }
            .Select(kind => new Icon { Kind = kind, Foreground = Brushes.CornflowerBlue }).ToArray();
        var files = new FileIcon[]
        {
            new() { FileName = "main.c" }, new() { FileName = "中文.hpp" }, new() { FileName = "CMakeLists.txt" },
            new() { FileName = "other.xyz" }, new() { IsDirectory = true }, new() { IsDirectory = true, IsExpanded = true }
        };
        var hashes = new List<string>();
        Measure(icons);
        Measure(files);
        foreach (var background in new[] { Brushes.Black, Brushes.White, Brushes.Black })
        {
            app.Resources["Background"] = background;
            foreach (var item in icons)
            {
                item.Foreground = background == Brushes.White ? Brushes.Navy : Brushes.CornflowerBlue;
                hashes.Add(Pixels(item));
            }
            foreach (var item in files)
            {
                hashes.Add(Pixels(item));
            }
        }
        var count = icons.Length + files.Length;
        if (!hashes.Take(count).SequenceEqual(hashes.Skip(2 * count)) ||
            hashes.Take(count).Zip(hashes.Skip(count)).Any(pair => pair.First == pair.Second) || hashes[count - 1] == hashes[count - 2])
        {
            throw new InvalidOperationException("切换主题或目录展开状态后图标没有正确更新。");
        }
        File.WriteAllText(Path.Combine(output, "pixels.json"), JsonSerializer.Serialize(hashes));

        void Measure<T>(T[] items) where T : FrameworkElement
        {
            foreach (var item in items)
            {
                item.Measure(new Size(20, 20));
                item.Arrange(new Rect(0, 0, 20, 20));
            }
            var draw = Draw<T>();
            var visual = new DrawingVisual();
            var results = new List<(double Ms, long Bytes)>();
            for (var run = 0; run < 4; run++)
            {
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var start = Stopwatch.GetTimestamp();
                for (var i = 0; i < 3000; i++)
                {
                    using var context = visual.RenderOpen();
                    draw(items[i % items.Length], context);
                }
                if (run > 0)
                {
                    results.Add((Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - allocated));
                }
            }
            var sample = results.OrderBy(s => s.Ms).ElementAt(1);
            var line = $"{typeof(T).Name}: {sample.Ms:F2} ms, {sample.Bytes} B";
            Console.WriteLine(line);
            File.AppendAllText(Path.Combine(output, "results.txt"), line + Environment.NewLine);
        }
    }

    private static Action<T, DrawingContext> Draw<T>() => typeof(T)
        .GetMethod("OnRender", BindingFlags.NonPublic | BindingFlags.Instance)!.CreateDelegate<Action<T, DrawingContext>>();

    private static string Pixels<T>(T item) where T : FrameworkElement
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            Draw<T>()(item, context);
        }
        var image = new RenderTargetBitmap(20, 20, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        var pixels = new byte[20 * 20 * 4];
        image.CopyPixels(pixels, 80, 0);
        return Convert.ToHexString(SHA256.HashData(pixels));
    }
}
