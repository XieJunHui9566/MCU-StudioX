namespace StudioX.Engine;

using System.Text.Json;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

/// <summary>只复用当前进程亲自完成并核对过的 IDF 构建。磁盘上的凭据不能建立信任。</summary>
internal sealed class EspressifBuildReuse
{
    private static readonly Dictionary<string, EspressifBuildReuse> Candidates = new(HostPlatform.PathComparer);
    private readonly BuildReceipt receipt;
    private readonly ProjectBuildSettings settings;
    private readonly string[] artifacts;
    private readonly string paths;
    private readonly Evidence published, execution;

    private EspressifBuildReuse(BuildReceipt receipt, ProjectBuildSettings settings, string[] artifacts,
        string paths, Evidence published, Evidence execution)
    {
        this.receipt = receipt;
        this.settings = settings;
        this.artifacts = artifacts;
        this.paths = paths;
        this.published = published;
        this.execution = execution;
    }

    // 在统一入口删除凭据之前一次性取出，配置、校验失败、构建取消都不能遗留可用候选。
    internal static EspressifBuildReuse? Take(string root, string receiptPath, bool configureOnly)
    {
        EspressifBuildReuse? candidate;
        lock (Candidates)

        {
            if (!Candidates.Remove(root, out candidate) || configureOnly)
            {
                return null;
            }
        }
        try
        {
            var expected = JsonSerializer.SerializeToUtf8Bytes(candidate.receipt, JsonStore.Options);
            using var file = File.OpenRead(receiptPath);
            if (file.Length != expected.Length)
            {
                return null;
            }
            var actual = new byte[expected.Length];
            file.ReadExactly(actual);
            return actual.AsSpan().SequenceEqual(expected) ? candidate : null;
        }
        catch (Exception error) when (OptionalFailure(error))
        {
            return null;
        }
    }

    internal void Remember(string root)
    {
        lock (Candidates)
        {
            if (Candidates.Count >= 4)
            {
                Candidates.Remove(Candidates.Keys.First());
            }
            Candidates[root] = this;
        }
    }

    internal static async Task<EspressifBuildReuse?> CaptureAsync(string root, string stage, ResolvedToolset tools,
        ProjectBuildSettings settings, BuildReceipt receipt, string[] artifacts, CancellationToken token)
    {
        try
        {
            if (receipt.ToolFingerprint != tools.Fingerprint || receipt.SourceStamp is null ||
                receipt.EspressifLayout is null || artifacts.Length == 0 || !artifacts.All(File.Exists) ||
                File.Exists(Path.Combine(root, ".git")) ||
                !await EspressifReuseInputs.EligibleAsync(stage, tools.RootDirectory, token))

            {
                return null;
            }
            var execution = Evidence.Capture(stage, token);
            var published = Evidence.Capture(root, token);
            if (receipt.SourceStamp != await DebugSourceStamp.ComputeAsync(root, token))
            {
                return null;
            }
            return new(receipt, settings, artifacts, Paths(stage, tools), published, execution);
        }
        catch (Exception error) when (OptionalFailure(error))
        {
            // 仅影响下一次构建。无法证明输入稳定时，照常使用原生 IDF 入口。
            return null;
        }
    }

    // 发布时会对布局中的路径做映射。确认最终字节与本次构建的每一项下载和调试凭据相符。
    internal static bool ImagesMatch(string root, BuildReceipt receipt, CancellationToken token)
    {
        var layout = receipt.EspressifLayout!;
        if (layout.Images.Length == 0 || layout.Images.Length != receipt.Images.Length ||
            receipt.Images.Count(image => image.SymbolsPath is not null) != 1 ||
            layout.FlasherArgumentsSha256 != Hash(layout.FlasherArgumentsRelativePath))
        {
            return false;
        }
        for (var i = 0; i < receipt.Images.Length; ++i)
        {
            var image = receipt.Images[i];
            if (image.RelativePath != layout.Images[i].RelativePath || image.Sha256 != layout.Images[i].Sha256 ||
                image.Sha256 != Hash(image.RelativePath) ||
                image.SymbolsPath is not null && image.SymbolsSha256 != Hash(image.SymbolsPath))
            {
                return false;
            }
        }
        return true;

        string Hash(string relative)
        {
            using var stream = File.OpenRead(PathBoundary.Resolve(root, relative));
            return Convert.ToHexString(ToolsetCatalog.HashToolFile(stream, token));
        }
    }

    private static string Paths(string stage, ResolvedToolset tools) =>
        string.Join('\n', stage, tools.RootDirectory, EspressifNativePath.For(stage),
            EspressifNativePath.For(tools.RootDirectory), EspressifNativePath.ForExecutable(tools.Tool("python")));

    internal async Task<BuildReport?> TryReuseAsync(string root, string stage, ProjectManifest project,
        ResolvedToolset tools, ProjectBuildSettings current, IProgress<string>? progress, IProgress<string>? output,
        CancellationToken token)
    {
        if (receipt.Project != project || receipt.ToolFingerprint != tools.Fingerprint || settings != current ||
            paths != Paths(stage, tools))
        {
            return null;
        }
        progress?.Report("核对 ESP-IDF 工程、构建图和已发布映像…");
        try
        {
            if (!execution.Matches(stage, token))
            {
                // 私有构建图或中间文件发生变化，不能让 Ninja 依靠时间戳继续使用旧对象。
                File.Delete(PathBoundary.Resolve(stage, ".build/studiox-idf-runtime.json"));
                return null;
            }
            if (!published.Matches(root, token) || !ImagesMatch(root, receipt, token) ||
                receipt.SourceStamp != await DebugSourceStamp.ComputeAsync(root, token) ||
                receipt.Project != await ProjectService.ReadAsync(root, token))
            {
                return null;
            }
        }
        catch (Exception error) when (OptionalFailure(error))
        {
            return null;
        }

        const string message = "ESP-IDF 工程、工具链、构建图和产物校验通过，复用本次会话的成功构建。";
        var log = PathBoundary.Resolve(root, ".build/studiox-build.log");
        var destination = PathBoundary.Resolve(root, BuildReceipt.RelativePath);
        try
        {
            output?.Report(message + Environment.NewLine);
            await JsonStore.WriteAsync(destination, receipt, token);
            token.ThrowIfCancellationRequested();
            Remember(root);
            // 保留生成这些产物时的完整原生诊断，不用本次复用提示覆盖。
            return new(true, message + Environment.NewLine, artifacts.ToArray(), log, 0);
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
    }

    private static bool OptionalFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        StudioXException or ArgumentException or JsonException or KeyNotFoundException or InvalidOperationException;

    // 包括空目录、隐藏文件、任意嵌入资源、所有中间文件和已映射的发布副本。元数据只用于快速否决。
    internal sealed record Evidence(ToolsetSnapshot Snapshot, string Digest)
    {
        internal static Evidence Capture(string root, CancellationToken token)
        {
            var snapshot = ToolsetSnapshot.Capture(root, token, 2048);
            var digest = Hash(root, snapshot, token);
            if (!snapshot.MatchesDirectory(root, token))

            {
                throw new IOException("核对 IDF 构建结果期间文件发生变化。");
            }
            return new(snapshot, digest);
        }

        internal bool Matches(string root, CancellationToken token) =>
            Snapshot.MatchesDirectory(root, token) &&
            Digest == Hash(root, Snapshot, token) &&
            Snapshot.MatchesDirectory(root, token);

        private static string Hash(string root, ToolsetSnapshot snapshot, CancellationToken token) =>
            SourceFingerprint.ComputeRelative(root, snapshot.Files.Where(file =>
                !file.Equals(".git", HostPlatform.PathComparison) && !file.StartsWith(".git/", HostPlatform.PathComparison))
                .Order(StringComparer.Ordinal), token);
    }
}
