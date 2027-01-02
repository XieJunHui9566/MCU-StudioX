namespace StudioX.Application.Mcp;

using System.Text.Json.Serialization;
using StudioX.Engine;
using StudioX.Foundation;

internal sealed partial class HardwareContextMcpTools
{
    // 仅投影构建记录中的身份和摘要。下载前的完整文件、源码及工具校验仍由各后端执行。
    private sealed record BuildEvidence(string Status, DateTime? RecordedUtc = null, string? SourceStamp = null,
        int? ImageCount = null, object? Images = null, [property: JsonIgnore] string? ToolFingerprint = null)
    {
        public bool SourceHashVerified => false;
        public bool ImageHashVerified => false;
        public bool ToolHashVerified => false;
        public bool Truncated => ImageCount > 6;
    }

    private async Task<BuildEvidence> BuildAsync(ProjectManifest project, IReadOnlyDictionary<string, string> pins,
        bool inputsCurrent, CancellationToken token)
    {
        if (SavedBuildEvidence.ReceiptPath(project) is not { } relative)
        {
            return new("notApplicable");
        }
        var path = PathBoundary.Resolve(Project, relative);
        if (!File.Exists(path))
        {
            return new("missing");
        }
        var recordedUtc = File.GetLastWriteTimeUtc(path);
        var saved = await SavedBuildEvidence.ReadAsync(Project, project, pins, token).ConfigureAwait(false);
        var images = saved.Images;
        static bool Artifact(string? file) => file?.StartsWith(".build/", StringComparison.Ordinal) == true;
        if (Digest(saved.ToolFingerprint) == null || images.Any(i => !Artifact(i.RelativePath) ||
            i.Format is not ("elf" or "bin" or "ihex") || Digest(i.Sha256) == null ||
            (i.SymbolsPath == null ? i.SymbolsSha256 != null : !Artifact(i.SymbolsPath) || Digest(i.SymbolsSha256) == null)) ||
            images.DistinctBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase).Count() != images.Length)

        {
            return new("invalid");
        }
        bool Changed(string file, bool required = false)
        {
            token.ThrowIfCancellationRequested();
            var metadata = new FileInfo(PathBoundary.Resolve(Project, file));
            return metadata.Exists ? metadata.LastWriteTimeUtc > recordedUtc || required && metadata.Length == 0 : required;
        }
        // 构建期间输入变化时原生后端会主动撤下 SourceStamp。不能继续沿用这次的内存统计。
        var stale = !inputsCurrent || saved.BindingChanged || Digest(saved.SourceStamp) == null
            || pins.TryGetValue(project.ToolsetId, out var pin) && !pin.Equals(saved.ToolFingerprint, StringComparison.OrdinalIgnoreCase)
            || Changed(".studiox/project.json", true) || Changed(ProjectBuildSettings.RelativePath)
            || Changed(project.EntryFile ?? (project.CubeMx == null ? "src/main.c" : "Core/Src/main.c"), project.Arduino != null)
            || project.Kind is ProjectKind.Pack or ProjectKind.Pic && Changed("device/manifest.json", true)
            || project.Espressif != null && Changed(EspressifModuleSettings.RelativePath)
            || project.GraphicalConfiguration is { } graphical && Changed(graphical.Path, true)
            || project.CubeMx is { } cube && (Changed(cube.IocFile, true) || Changed("CMakePresets.json") || Changed(cube.ToolchainFile))
            || project.Vendor?.StandaloneCMake == true && Changed("CMakeLists.txt", true)
            || project.Vendor is { StandaloneCMake: false } vendor && (Changed(vendor.ConfigurationFile, true) ||
                vendor.Generator == "GD32 Embedded Builder" && Changed(".cproject", true))
            || project.PinMapping is { } mapping && Changed(mapping.PinMapFile, true)
            || project.Logic is { } logic && Changed(logic.VerilogFile, true)
            || images.Any(i => Changed(i.RelativePath, true) || i.SymbolsPath is { } symbols && symbols != i.RelativePath && Changed(symbols, true))
            || File.GetLastWriteTimeUtc(path) != recordedUtc;
        return new(stale ? "stale" : "unverified", recordedUtc, Digest(saved.SourceStamp),
            images.Length, images.Take(6).Select(i => new { i.Format, i.Sha256 }), saved.ToolFingerprint);
    }

    private const string MemoryPath = SavedBuildEvidence.MemoryPath;
    private sealed record MemoryInput(string RelativePath, long Length, DateTime ModifiedUtc);
    private sealed record MemoryRecord(ProjectManifest? Project, BuildMemoryReport? Report, MemoryInput[]? Inputs,
        int AnalysisVersion, string? ToolFingerprint, string? SourceStamp);

    // BuildMemoryService 可能启动分析和写入缓存。这里只读取历史统计，核对已登记输入的时间与长度。
    private async Task<object> MemoryAsync(ProjectManifest project, BuildEvidence? build, CancellationToken token)
    {
        if (!Exists(MemoryPath))
        {
            return new
            {
                status = "missing"
            };
        }
        if (build is not { Status: "unverified", RecordedUtc: { } recorded } ||
            File.GetLastWriteTimeUtc(PathBoundary.Resolve(Project, MemoryPath)) < recorded)

        {
            return new
            {
                status = "stale"
            };
        }
        var record = await Metadata<MemoryRecord>(MemoryPath, 256 * 1024, token).ConfigureAwait(false);
        if (record.AnalysisVersion != SavedBuildEvidence.MemoryVersion || record.Project != project ||
            record.ToolFingerprint != (project.Espressif == null ? null : build.ToolFingerprint) ||
            record.SourceStamp != (project.Espressif == null ? null : build.SourceStamp))

        {
            return new
            {
                status = "stale"
            };
        }
        if (record.Inputs is not { Length: > 0 and <= 48 } || record.Report?.Targets is not { Count: > 0 } targets ||
            targets.Any(t => t?.Regions == null || t.Diagnostic != null || t.Regions.Any(r => r == null)))

        {
            return new
            {
                status = "invalid"
            };
        }
        foreach (var input in record.Inputs)
        {
            token.ThrowIfCancellationRequested();
            if (input == null)
            {
                return new
                {
                    status = "invalid"
                };
            }
            var file = new FileInfo(PathBoundary.Resolve(Project, input.RelativePath));
            if (!file.Exists || file.Length != input.Length || file.LastWriteTimeUtc != input.ModifiedUtc)

            {
                return new
                {
                    status = "stale"
                };
            }
        }
        var logic = record.Report.LogicUsage;
        return new
        {
            status = "historical",
            runtimeUsage = false,
            truncated = targets.Count > 2 || targets.Any(t => t.Regions.Count > 8),
            targets = targets.Take(2).Select(t => new
            {
                t.BuiltAtUtc,
                regions = t.Regions.Take(8).Select(r => new
                {
                    name = Id(r.Name),
                    origin = $"0x{r.Origin:X8}",
                    r.Capacity,
                    r.Used,
                    r.IsLogical
                })
            }),
            logic = logic == null ? null : new
            {
                logic.Used,
                logic.Capacity
            }
        };
    }
}
