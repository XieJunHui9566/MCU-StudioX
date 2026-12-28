namespace StudioX.Engine.Arduino;

/// <summary>遍历 sketch 的实际输入，拒绝链接；构建前后与上传前共用同一内容摘要。</summary>
public static class ArduinoSourceSnapshot
{
    public static IEnumerable<string> Files(string root, string relative = "")
        => ProjectSourceSnapshot.Files(root, relative);

    public static Task<string> HashAsync(string root, bool includeProject, CancellationToken token)
        => ProjectSourceSnapshot.HashAsync(root, includeProject, token);
}
