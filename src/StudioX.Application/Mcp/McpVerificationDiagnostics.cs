namespace StudioX.Application.Mcp;

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>诊断保留工程相对位置。链接错误、工具错误等没有可靠位置时返回空位置，原始日志另存。</summary>
internal sealed record McpVerificationDiagnostic(string severity, string? path, int? line, int? column, string message);

internal static partial class McpVerificationDiagnostics
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static string Serialize(object response)
    {
        // 控制字符转义、深目录等会使序列化后的长度大于原摘要。保留合法 JSON，避免 Agent 在 32000 字符处截断。
        const int budget = 31_500;
        var text = JsonSerializer.Serialize(response, Json);
        if (text.Length <= budget)
        {
            return text;
        }
        var root = JsonNode.Parse(text)!.AsObject();
        root["summaryTruncated"] = true;
        var build = root["build"] ?? root;
        build["log"] = "[摘要过长，请查看原始日志]";
        if (build["artifacts"] is JsonArray paths)

        {
            while (paths.Count > 1)
            {
                paths.RemoveAt(paths.Count - 1);
            }
        }
        if (root["diagnostics"] is JsonArray diagnostics && diagnostics.Count > 2)
        {
            root["diagnosticsTruncated"] = true;
            while (diagnostics.Count > 2)
            {
                diagnostics.RemoveAt(diagnostics.Count - 1);
            }
        }
        var rtl = root["simulation"] ?? root;
        if (rtl["signals"] is JsonArray signals)
        {
            rtl["log"] = "[摘要过长，请查看原始日志]";
            rtl["Warnings"] = new JsonArray();
            if (signals.Count > 2)
            {
                rtl["signalsTruncated"] = true;
            }
            while (signals.Count > 2)
            {
                signals.RemoveAt(signals.Count - 1);
            }
        }
        return root.ToJsonString(Json);
    }

    internal static string Clip(string value, int length) =>
        value.Length <= length ? value : value[..length] + "…";

    internal static McpVerificationDiagnostic[] Parse(string project, string log, CancellationToken token, out bool truncated)
    {
        // 构建引擎保留完整原文。仅对有界窗口做诊断解析，避免在 MCP 再次复制整份长日志。
        const int window = 128 * 1024;
        truncated = log.Length > 2 * window;
        if (truncated)
        {
            log = string.Concat(log.AsSpan(0, window), "\n", log.AsSpan(log.Length - window));
        }
        // SDCC 在严重程度后附加数字编号，转换后沿用工作台对源码路径和重解析点的校验。
        if (log.Contains(": error ", StringComparison.Ordinal) || log.Contains(": warning ", StringComparison.Ordinal))
        {
            log = Sdcc().Replace(log, "$1: $2: [$3] ");
        }
        var parsed = BuildDiagnostics.Parse(project, log, token);
        truncated |= parsed.Count > 8;
        return parsed.OrderBy(d => d.IsWarning).Take(8).Select(d => new McpVerificationDiagnostic(
            d.IsWarning ? "warning" : "error", d.RelativePath.Length <= 240 ? d.RelativePath : null,
            d.Line, d.Column > 0 ? d.Column : null, Clip(d.Message, 360))).ToArray();
    }

    [GeneratedRegex(@"(:[0-9]+): (error|warning) ([0-9]+):[ \t]*", RegexOptions.CultureInvariant)]
    private static partial Regex Sdcc();

    internal static McpVerificationDiagnostic Error(string message) => new("error", null, null, null, Clip(message, 480));

    internal static McpVerificationDiagnostic RtlError(string project, string message)
    {
        var match = RtlLocation().Match(message);
        if (match.Success && int.TryParse(match.Groups["line"].Value, out var line) && line > 0)
        {
            var path = match.Groups["file"].Value.Replace('\\', '/');
            try
            {
                if (McpWorkspacePathPolicy.IsWorkspaceSourceFile(path) && File.Exists(PathBoundary.Resolve(project, path)))

                {
                    return new("error", path, line, null, Clip(message, 480));
                }
            }
            catch (StudioXException error) when (error.Code is "PATH_LINK" or "PATH_ESCAPE" or "PATH_UNSAFE")
            {
                // 日志可能来自用户编写的 testbench，只返回原文，不生成可跳转的外部路径。
            }
        }
        return Error(message);
    }

    [GeneratedRegex(@"(?:^|[ \t])source[/\\](?<file>[^:\r\n]{1,240}):(?<line>[0-9]+):", RegexOptions.CultureInvariant)]
    private static partial Regex RtlLocation();
}
