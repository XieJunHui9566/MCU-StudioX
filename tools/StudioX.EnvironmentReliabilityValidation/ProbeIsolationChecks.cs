namespace StudioX.EnvironmentReliabilityValidation;

using System.Diagnostics;
using StudioX.Engine;
using StudioX.Foundation;

internal static class ProbeIsolationChecks
{
    internal static async Task RunAsync(string runtime, string output, string[] selected)
    {
        if (Directory.Exists(output))
        {
            throw new ArgumentException("需要全新的验证目录。");
        }
        var data = Directory.CreateDirectory(Path.Combine(output, "隔离 数据")).FullName;
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        int count = 0;
        var failures = new List<string>();
        var missing = selected.ToHashSet(StringComparer.Ordinal);
        foreach (var folder in Directory.EnumerateDirectories(catalog.RootDirectory))

        {
            foreach (var version in Directory.EnumerateDirectories(folder))
            {
                var path = PathBoundary.Resolve(version, "toolset.json");
                if (!File.Exists(path))
                {
                    continue;
                }
                var manifest = await JsonStore.ReadAsync<ToolsetManifest>(path);
                var roles = manifest.Executables.Keys.Where(key => key is "ninja" or "cmake" or "sdcc" or "gcc" or
                    "gxx" or "gdb" or "openocd" or "python" or "git" || key.StartsWith("gdb-", StringComparison.Ordinal)
                    || key.StartsWith("gcc-", StringComparison.Ordinal) || key.StartsWith("gxx-", StringComparison.Ordinal))
                    .Where(key => selected.Length == 0 || selected.Contains(manifest.Id + "/" + key)).ToArray();
                if (roles.Length == 0)
                {
                    continue;
                }
                var tools = await catalog.ResolveAsync(manifest.Id, manifest.Version, manifest.CompilerId);
                foreach (var role in roles)
                {
                    var name = manifest.Id + "/" + role;
                    missing.Remove(name);
                    var timer = Stopwatch.StartNew();
                    try
                    {
                        var result = await ToolVersionProbe.RunAsync(tools, role, TimeSpan.FromSeconds(20), default);
                        var raw = result.StandardOutput + result.StandardError;
                        if (!result.Success || string.IsNullOrWhiteSpace(raw))

                        {
                            throw new InvalidOperationException($"exit={result.ExitCode:X} {raw}");
                        }
                        Console.WriteLine($"PASS {name} {timer.ElapsedMilliseconds} ms {raw.Trim().Split('\n')[0]}");
                        count++;
                    }
                    catch (Exception error)
                    {
                        Console.WriteLine($"FAIL {name} {error}");
                        failures.Add(name);
                    }
                }
            }
        }
        if (count == 0 || missing.Count != 0 || failures.Count != 0 ||
            Directory.EnumerateFileSystemEntries(Path.Combine(data, "tool-sessions")).Any())

        {
            throw new InvalidOperationException($"Probes {count}, failed {string.Join(',', failures)}, missing {string.Join(',', missing)}. Check session cleanup.");
        }
        Console.WriteLine($"PASS {count} probes, no sessions remaining");
    }
}
