namespace StudioX.Engine;

using System.Security.Cryptography;
using StudioX.Foundation;

internal sealed record BuiltImage(string RelativePath, string Format, string Sha256, string? SymbolsPath = null, string? SymbolsSha256 = null);
internal sealed record BuildReceipt(ProjectManifest Project, string ToolFingerprint, BuiltImage[] Images, string? SourceStamp = null,
    EspressifFlashLayout? EspressifLayout = null, string[]? CompiledSources = null, IReadOnlyDictionary<string, string>? AnalysisInputs = null,
    BuildAssemblyFile[]? AssemblyFiles = null)
{
    internal const string RelativePath = ".build/studiox-build-receipt.json";
    internal static async Task WriteAsync(string root, ProjectManifest project, string fingerprint, string[] images, CancellationToken token, string? sourceStamp = null,
        string[]? analysisFiles = null)
    {
        var sdcc = project.ToolsetId is "stc.sdcc" or Mx251Profile.ToolsetId;
        var elfImage = project.Kind is ProjectKind.CubeMx or ProjectKind.Vendor || Py32PackTarget.Supports(project);
        var cdb = sdcc && !elfImage && (await ProjectBuildSettings.ReadAsync(root, token)).DebugInfo == CompilerDebugInfo.Standard;
        string Relative(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
        string? Symbols(string image)
        {
            if (elfImage)
            {
                return Relative(image);
            }
            if (sdcc && !cdb)
            {
                return null;
            }
            var path = Path.ChangeExtension(image, sdcc ? ".cdb" : ".elf");
            return File.Exists(path) ? Relative(path) : null;
        }

        // 固件、符号及分析文件独立计算哈希。同一 ELF 兼作镜像和符号时仍只读取一次。
        var targets = images.Select(image => (Image: Relative(image), Symbols: Symbols(image))).ToArray();
        var analysisPaths = analysisFiles?.Select(Relative).ToArray();
        var files = targets.Select(t => t.Image).Concat(targets.Select(t => t.Symbols).OfType<string>())
            .Concat(analysisPaths ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var digests = new string[files.Length];
        await BuildParallelism.HashFilesAsync(Enumerable.Range(0, files.Length), files.Length, token, (i, stop) =>
        {
            using var stream = File.OpenRead(PathBoundary.Resolve(root, files[i]));
            digests[i] = Convert.ToHexString(ToolsetCatalog.HashToolFile(stream, stop));
        });
        var hashes = files.Zip(digests).ToDictionary(pair => pair.First, pair => pair.Second, StringComparer.Ordinal);
        var entries = targets.Select(t => new BuiltImage(t.Image, elfImage ? "elf" : sdcc ? "ihex" : "bin",
            hashes[t.Image], t.Symbols, t.Symbols is null ? null : hashes[t.Symbols])).ToArray();
        var sources = project.ToolsetId == "stc.sdcc" && entries.Any(entry => entry.SymbolsPath is not null) ? await StcDebugArtifacts.ReadCompiledSourcesAsync(root, token) : null;
        var analysis = analysisPaths?.ToDictionary(path => path, path => hashes[path], StringComparer.Ordinal);
        var assembly = await BuildAssemblyService.CaptureAsync(root, project, token);
        await JsonStore.WriteAsync(PathBoundary.Resolve(root, RelativePath), new BuildReceipt(project, fingerprint, entries, sourceStamp,
            CompiledSources: sources, AnalysisInputs: analysis, AssemblyFiles: assembly), token);
    }

    internal static async Task WriteEspressifAsync(string root, ProjectManifest project, string fingerprint,
        EspressifFlashLayout layout, string appBin, string appSymbols, CancellationToken token, string? sourceStamp)
    {
        var appRelative = Path.GetRelativePath(root, appBin).Replace('\\', '/');
        var symbolsRelative = Path.GetRelativePath(root, appSymbols).Replace('\\', '/');
        await using var symbols = File.OpenRead(PathBoundary.Resolve(root, symbolsRelative));
        var symbolsHash = Convert.ToHexString(await SHA256.HashDataAsync(symbols, token));
        // 引导程序、分区表和应用程序共同组成一次下载；每个映像均固定实际生成的偏移和哈希。
        var images = layout.Images.Select(image => new BuiltImage(image.RelativePath, "bin", image.Sha256,
            image.RelativePath.Equals(appRelative, StringComparison.OrdinalIgnoreCase) ? symbolsRelative : null,
            image.RelativePath.Equals(appRelative, StringComparison.OrdinalIgnoreCase) ? symbolsHash : null)).ToArray();
        if (images.Count(image => image.SymbolsPath is not null) != 1)
        {
            throw new StudioXException("ESPRESSIF_APP_IMAGE", "原生下载布局没有包含唯一的应用程序映像。");
        }
        await JsonStore.WriteAsync(PathBoundary.Resolve(root, RelativePath),
            new BuildReceipt(project, fingerprint, images, sourceStamp, layout), token);
    }
}
