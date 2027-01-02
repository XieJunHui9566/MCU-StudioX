namespace StudioX.Engine;

using StudioX.Foundation;

/// <summary>在已有源码扫描中补齐非标准文件。额外输入过大或无法稳定读取时直接运行 CMake。</summary>
internal sealed class CubeMxEditorInputs
{
    private readonly List<string> extra = [];
    // CubeMX 的 CMSIS 目录可能同时带有 GCC、IAR、MDK 的多套 DSP 库，仅 F1 的附加文件就超过 32 MiB。
    private long remaining = 128 * 1024 * 1024;
    internal void Disable() => remaining = -1;

    internal void Add(FileInfo file)
    {
        if (remaining < 0)
        {
            return;
        }
        remaining -= file.Length;
        if (remaining >= 0)
        {
            extra.Add(file.FullName);
        }
    }

    internal CubeMxEditorCache? Capture(string root, string data, string source, ResolvedToolset tools, CancellationToken token)
    {
        if (remaining < 0)
        {
            return null;
        }
        try
        {
            extra.Add(PathBoundary.Resolve(root, SourceFingerprint.ProjectFile));
            extra.Add(PathBoundary.Resolve(root, ".studiox/toolchain.lock.json"));
            var supplemental = SourceFingerprint.Compute(extra.Order(StringComparer.Ordinal)
                .Select(path => (Path.GetRelativePath(root, path).Replace('\\', '/'), path)), token);
            return new(root, CubeMxBuildWorkspace.Parent(data, root), source, supplemental, tools.RootDirectory, tools.Fingerprint);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or StudioXException)
        {
            // 可选缓存无法取证不应阻止正常的配置流程。
            return null;
        }
    }
}
