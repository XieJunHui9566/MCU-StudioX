namespace StudioX.Engine.Arduino;

using System.Diagnostics;
using StudioX.Foundation;

/// <summary>仅管理本次首次准备的临时副本。调用方持有此版本缓存的独占租约，核验通过后同卷发布。</summary>
internal sealed class ArduinoSeedStage : IDisposable
{
    private readonly string cache;
    private readonly string name = "seed-" + Guid.NewGuid().ToString("N");
    private bool published;

    internal ArduinoSeedStage(string cache)
    {
        this.cache = cache;
        DirectoryPath = PathBoundary.Resolve(cache, name);
        if (Directory.Exists(DirectoryPath))

        {
            throw new StudioXException("ARDUINO_STAGE", "Arduino 私有副本临时目录已存在。");
        }
        Directory.CreateDirectory(DirectoryPath);
    }

    internal string DirectoryPath
    {
        get;
    }

    internal void PrepareCompression() => PrivateDirectoryCompression.Enable(cache, name);

    internal void Publish()
    {
        Directory.Move(PathBoundary.Resolve(cache, name), PathBoundary.Resolve(cache, "data"));
        published = true;
    }

    public void Dispose()
    {
        if (published)
        {
            return;
        }
        try
        {
            // 取消、磁盘空间不足或哈希错误时，只回收本次新建的目录。出现链接或占用时保留现场。
            var stage = PathBoundary.Resolve(cache, name);
            if (!Directory.Exists(stage))
            {
                return;
            }
            _ = ToolsetSnapshot.Capture(stage, CancellationToken.None);
            Directory.Delete(stage, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or StudioXException)
        {
            Trace.TraceWarning("无法回收 Arduino 临时副本 {0}：{1}", DirectoryPath, error.Message);
        }
    }
}
