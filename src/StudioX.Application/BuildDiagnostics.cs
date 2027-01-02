namespace StudioX.Application;

using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>从实际构建输出提取源文件位置；不推测没有行号的链接错误。</summary>
public static partial class BuildDiagnostics
{
    public static IReadOnlyList<BuildDiagnostic> Parse(string project, string output) => Parse(project, output, default);

    public static IReadOnlyList<BuildDiagnostic> Parse(string project, string output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = new List<BuildDiagnostic>();
        var seen = new HashSet<BuildDiagnostic>();
        // CMake 与独立 RTL 检查均相对源码根目录，Ninja 的相对路径以 .build 为基准。
        var paths = new Dictionary<(string File, bool FromRoot), string>();
        var lines = output.AsSpan().EnumerateLines();
        while (lines.MoveNext())
        {
            token.ThrowIfCancellationRequested();
            var current = StripAnsi(lines.Current);
            if (!current.Contains(':'))
            {
                continue;
            }
            var compiler = current.Contains("error:", StringComparison.OrdinalIgnoreCase) || current.Contains("warning:", StringComparison.OrdinalIgnoreCase);
            var match = compiler ? Compiler().Match(current.TrimStart().ToString()) : Match.Empty;
            if (compiler && !match.Success && current.Contains(" at ", StringComparison.Ordinal))

            {
                match = YosysLocation().Match(current.TrimStart().ToString());
            }
            var cmake = !match.Success;
            if (cmake && current.StartsWith("CMake ", StringComparison.OrdinalIgnoreCase))
            {
                match = CMake().Match(current.ToString());
            }
            if (!match.Success || !int.TryParse(match.Groups["line"].ValueSpan, out var line) || line < 1)
            {
                continue;
            }
            var file = match.Groups["file"].Value;
            var fromRoot = cmake || StudioX.Engine.Hdl.HdlEditorAnalysis.Supports(file);
            if (!paths.TryGetValue((file, fromRoot), out var path))
            {
                path = ResolvePath(project, file, fromRoot);
                if (path is null)
                {
                    continue;
                }
                paths.Add((file, fromRoot), path);
            }
            var column = int.TryParse(match.Groups["column"].ValueSpan, out var parsed) ? Math.Max(0, parsed) : 0;
            var message = match.Groups["message"].ValueSpan.Trim().ToString();
            if (cmake)
            {
                // 复制当前枚举位置来预读缩进正文，不消费下一条独立诊断。
                var next = lines;
                var body = new StringBuilder(message);
                while (next.MoveNext())
                {
                    token.ThrowIfCancellationRequested();
                    var continuation = StripAnsi(next.Current);
                    if (continuation.IsEmpty ? body.Length > 0 : !char.IsWhiteSpace(continuation[0]))
                    {
                        break;
                    }
                    var part = continuation.Trim();
                    if (!part.IsEmpty)
                    {
                        if (body.Length > 0)
                        {
                            body.Append('\n');
                        }
                        body.Append(part);
                    }
                }
                message = body.ToString();
            }
            var warning = match.Groups["severity"].ValueSpan.StartsWith("warning", StringComparison.OrdinalIgnoreCase);
            var diagnostic = new BuildDiagnostic(path, line, column, warning, message.Length == 0 ? current.Trim().ToString() : message);
            if (seen.Add(diagnostic))
            {
                result.Add(diagnostic);
            }
        }
        return result.ToArray();
    }

    private static ReadOnlySpan<char> StripAnsi(ReadOnlySpan<char> line) =>
        line.Contains('\x1b') ? Ansi().Replace(line.ToString(), "").AsSpan() : line;

    private static string? ResolvePath(string project, string file, bool fromRoot)
    {
        try
        {
            var root = Path.GetFullPath(project);
            file = file.Trim().Trim('"', '\'').Replace('/', Path.DirectorySeparatorChar);
            if (file.StartsWith('<'))
            {
                return null;
            }
            var candidates = Path.IsPathRooted(file) ? [file] : fromRoot
                ? new[] { Path.Combine(root, file), Path.Combine(root, ".build", file) }
                : [Path.Combine(root, ".build", file), Path.Combine(root, file)];
            foreach (var candidate in candidates)
            {
                var absolute = Path.GetFullPath(candidate);
                var relative = Path.GetRelativePath(root, absolute).Replace('\\', '/');
                if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
                {
                    continue;
                }
                try
                {
                    if (File.Exists(PathBoundary.Resolve(root, relative)))
                    {
                        return relative;
                    }
                }
                catch (StudioXException error) when (error.Code is "PATH_LINK" or "PATH_ESCAPE" or "PATH_UNSAFE")
                {
                    // 不为工程外或重解析点下的路径生成可跳转标记，原始诊断仍在构建日志中。
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
        return null;
    }

    [GeneratedRegex(@"^(?<file>.+?):(?<line>\d+)(?::(?<column>\d+)|\.(?<column>\d+)(?:-\d+\.\d+)?)?:\s*(?<severity>fatal error|error|warning):\s*(?<message>.*)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Compiler();
    [GeneratedRegex(@"^(?<severity>ERROR|Warning):\s*(?<message>.+?) at (?<file>.+?\.s?vh?):(?<line>\d+)(?:\.(?<column>\d+)(?:-\d+\.\d+)?)?\.?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex YosysLocation();
    [GeneratedRegex(@"^CMake (?<severity>Error|Warning)(?: \([^)]*\))? at (?<file>.+?):(?<line>\d+)(?: \([^)]*\))?:\s*(?<message>.*)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CMake();
    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex Ansi();
}
