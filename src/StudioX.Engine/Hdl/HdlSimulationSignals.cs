namespace StudioX.Engine.Hdl;

using System.Text.RegularExpressions;

internal static partial class HdlSimulationSignals
{
    internal static bool IsRelativeName(string? name) => name is not null && RelativeNamePattern().IsMatch(name);

    internal static string[] Missing(string diagnostics, string top)
    {
        var prefix = top + ".";
        return CaptureBindingPattern().Matches(diagnostics).Select(match => match.Groups["name"].Value)
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(name => name[prefix.Length..]).Distinct(StringComparer.Ordinal).ToArray();
    }

    // vvp 的声明保留了预处理、参数展开和模块实例化之后的名称。只读编译结果，无需执行 testbench。
    internal static string[] Read(string path, string top, CancellationToken token)
    {
        var signals = new HashSet<string>(StringComparer.Ordinal);
        var scopes = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? scope = null;
        foreach (var line in File.ReadLines(path))
        {
            token.ThrowIfCancellationRequested();
            if (line.Contains(".scope", StringComparison.Ordinal))
            {
                var declaration = ScopePattern().Match(line);
                if (declaration.Success)
                {
                    var name = declaration.Groups["name"].Value;
                    var parent = ParentPattern().Match(line);
                    scope = !parent.Success && name == top ? "" : null;
                    if (parent.Success && scopes.GetValueOrDefault(parent.Groups["id"].Value) is { } prefix &&
                        declaration.Groups["type"].Value is "module" or "generate" or "begin" or "fork")
                    {
                        scope = prefix + name + ".";
                    }
                    scopes[declaration.Groups["id"].Value] = scope;
                }
                else if (ScopeResumePattern().Match(line) is { Success: true } resume)
                {
                    scope = scopes.GetValueOrDefault(resume.Groups["id"].Value);
                }
                continue;
            }
            if (scope is null || !(line.Contains(".net", StringComparison.Ordinal) || line.Contains(".var", StringComparison.Ordinal)))

            {
                continue;
            }
            var signal = SignalPattern().Match(line);
            if (signal.Success && signal.Groups["kind"].Value is not ("real" or "str" or "obj" or "darray"))
            {
                var name = scope + signal.Groups["name"].Value;
                if (IsRelativeName(name))
                {
                    signals.Add(name);
                }
            }
        }
        return signals.OrderBy(name => name.Count(character => character == '.')).ThenBy(name => name, StringComparer.Ordinal).ToArray();
    }

    [GeneratedRegex(@"\A(?:[A-Za-z_][A-Za-z0-9_$]*(?:\[-?\d+\])?\.)*[A-Za-z_][A-Za-z0-9_$]*\z")]
    private static partial Regex RelativeNamePattern();
    [GeneratedRegex(@"(?m)^capture\.v:\s*\d+:\s*error:\s*Unable to bind wire/reg/memory \x60(?<name>[^'\r\n]+)' in \x60studiox_capture'")]
    private static partial Regex CaptureBindingPattern();
    [GeneratedRegex(@"^(?<id>\S+)\s+\.scope\s+(?<type>\w+),\s*""(?<name>[^""\\]+)""")]
    private static partial Regex ScopePattern();
    [GeneratedRegex(@",\s*(?<id>S_[^\s;]+);\s*$")]
    private static partial Regex ParentPattern();
    [GeneratedRegex(@"^\s*\.scope\s+(?<id>S_[^\s;]+);\s*$")]
    private static partial Regex ScopeResumePattern();
    [GeneratedRegex(@"^\S+\s+\.(?:net8?|var)(?:/(?<kind>[^ \t]+))?\s+""(?<name>[^""\\]+)"",")]
    private static partial Regex SignalPattern();
}
