namespace StudioX.Engine;

using StudioX.Engine.Arduino;
using StudioX.Engine.Pic;
using StudioX.Foundation;

/// <summary>只读取成功构建记录中的声明。无源码遍历、工具解析或映像哈希，不提供下载资格。</summary>
public sealed record SavedBuildEvidence(string ToolFingerprint, string? SourceStamp, SavedBuildEvidence.Image[] Images, bool BindingChanged)
{
    public sealed record Image(string RelativePath, string Format, string Sha256, string? SymbolsPath = null, string? SymbolsSha256 = null);

    // 跳过汇编清单、编译源文件表等大字段，仅读取有界的镜像记录。
    private sealed record NativeReceipt(ProjectManifest? Project, string ToolFingerprint, Image[]? Images, string? SourceStamp);

    public const string MemoryPath = BuildMemoryService.SnapshotPath;
    public static int MemoryVersion => BuildMemoryService.AnalysisVersion;

    public static string? ReceiptPath(ProjectManifest project) => project.Kind switch
    {
        ProjectKind.Arduino => ArduinoBuildReceipt.RelativePath,
        ProjectKind.Pic => PicBuildReceipt.RelativePath,
        ProjectKind.MicroPython or ProjectKind.Zephyr => null,
        _ => BuildReceipt.RelativePath
    };

    public static async Task<SavedBuildEvidence> ReadAsync(string root, ProjectManifest project,
        IReadOnlyDictionary<string, string> pins, CancellationToken token)
    {
        var path = PathBoundary.Resolve(root, ReceiptPath(project) ?? throw Invalid());
        Task<T> Read<T>() => JsonStore.ReadBoundedAsync<T>(path, 2 * 1024 * 1024, "BUILD_EVIDENCE_SIZE", token);
        if (project.Kind == ProjectKind.Arduino)
        {
            var saved = await Read<ArduinoBuildReceipt>().ConfigureAwait(false);
            if (!ArduinoBuildService.MatchesOutput(project, saved) || !ValidDigest(saved.LibrariesSha256))
            {
                throw Invalid();
            }
            var dependencyLock = PathBoundary.Resolve(root, ArduinoDependencyLock.RelativePath);
            var changed = !File.Exists(dependencyLock) ||
                await JsonStore.ReadBoundedAsync<ArduinoDependencyLock>(dependencyLock, 64 * 1024, "ARDUINO_LOCK_SIZE", token).ConfigureAwait(false)
                    != new ArduinoDependencyLock(1, saved.ToolFingerprint, saved.LibrariesSha256);
            if (project.Arduino!.Platform.Id != "esp32")

            {
                return new(saved.ToolFingerprint, saved.SourceSha256, [new(saved.HexRelativePath, "ihex", saved.HexSha256)], changed);
            }

            var main = Path.GetFileName(saved.HexRelativePath);
            if (saved.UploadFiles is not { } files || !ArduinoBuildService.HasRequiredEspImages(project, files) ||
                files.Keys.Any(name => !ArduinoBuildService.IsEspImageName(name)) || files[main] != saved.HexSha256)

            {
                throw Invalid();
            }
            var directory = saved.HexRelativePath[..^main.Length];
            var images = files.OrderByDescending(pair => pair.Key == main)
                .Select(pair => new Image(directory + pair.Key, "bin", pair.Value)).ToArray();
            return new(saved.ToolFingerprint, saved.SourceSha256, images, changed);
        }
        if (project.Kind == ProjectKind.Pic)
        {
            var saved = await Read<PicBuildReceipt>().ConfigureAwait(false);
            if (!PicBuildService.MatchesOutputs(saved) || !ValidDigest(saved.BuildToolsFingerprint))
            {
                throw Invalid();
            }
            return new(saved.ToolFingerprint, saved.SourceSha256,
                [new(saved.HexRelativePath, "ihex", saved.HexSha256), new(saved.ElfRelativePath, "elf", saved.ElfSha256)],
                pins.TryGetValue(PicCMake.ToolsetId, out var cmake) &&
                !cmake.Equals(saved.BuildToolsFingerprint, StringComparison.OrdinalIgnoreCase));
        }
        var native = await Read<NativeReceipt>().ConfigureAwait(false);
        if (native.Images is not { Length: > 0 and <= 64 } || native.Images.Any(i => i == null))
        {
            throw Invalid();
        }
        return new(native.ToolFingerprint, native.SourceStamp, native.Images, native.Project != project);
    }

    private static bool ValidDigest(string? digest) => digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit);
    private static StudioXException Invalid() => new("BUILD_EVIDENCE_FORMAT", "构建记录的版本、产物列表或工具信息无效。");
}
