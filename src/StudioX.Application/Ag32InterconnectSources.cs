namespace StudioX.Application;

using System.Text.RegularExpressions;
using StudioX.Engine;

/// <summary>只显示当前工程中的文本匹配。不能由 C 调用或名字推断运行时 GPIO 方向。</summary>
public sealed class Ag32InterconnectSources
{
    private readonly List<Ag32SignalLocation> rows = [];

    public static async Task<Ag32InterconnectSources> ReadAsync(string root, ProjectManifest project,
        ProjectFileService files, CancellationToken token)
    {
        var result = new Ag32InterconnectSources();
        var logic = project.Logic!;
        var main = Ag32SystemSupport.FindMain(root, project);
        foreach (var path in new[] { main, Ag32SystemSupport.HeaderPath, logic.PinMapFile, logic.VerilogFile })
        {
            if (path is null || !File.Exists(StudioX.Foundation.PathBoundary.Resolve(root, path)))
            {
                continue;
            }
            var file = await files.ReadAsync(root, path, token).ConfigureAwait(false);
            using var reader = new StringReader(file.Text);
            for (var number = 1; reader.ReadLine() is { } line; number++)
            {
                if (line.Length > 4096 || string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                result.rows.Add(new(path, number, line));
            }
        }
        return result;
    }

    public Ag32SignalLocation[] Find(Ag32InternalWire? manual, Ag32InterconnectLink? link, string? port,
        CancellationToken token = default)
    {
        var signal = manual?.Signal ?? link?.Port.Name ?? port;
        if (string.IsNullOrEmpty(signal))
        {
            return [];
        }
        var names = new List<string> { Regex.Escape(signal) };
        if (manual is not null)
        {
            names.Add(Regex.Escape(manual.Function));
            names.Add(Regex.Escape(signal) + @"_(?:in|out_data|out_en)");
            if (manual.Function == manual.Gpio)

            {
                names.Add(manual.Gpio.Split('_')[0] + @"\s*,\s*GPIO_BIT" + manual.Gpio[^1]);
            }
        }
        if (link is not null)
        {
            names.Add(Regex.Escape(link.Function));
            names.Add("sx_link_" + Regex.Escape(signal) + "_[0-7]");
        }
        var match = new Regex(@"(?<![\w$])(?:" + string.Join("|", names) + @")(?![\w$])", RegexOptions.CultureInvariant);
        var result = new List<Ag32SignalLocation>();
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (!match.IsMatch(row.Code))
            {
                continue;
            }
            result.Add(row);
            if (result.Count == 100)
            {
                break;
            }
        }
        return result.ToArray();
    }
}
