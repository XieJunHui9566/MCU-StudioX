namespace StudioX.EnvironmentReliabilityValidation;

using System.Diagnostics;
using System.Text.Json;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>只污染本测试进程，子进程不输出宿主环境值。验证新键默认隔离和私有文件的实际去向。</summary>
internal static class SandboxChecks
{
    private static readonly string[] Unexpected = ["STUDIOX_UNDECLARED_TEST", "AWS_SECRET_ACCESS_KEY", "HTTP_PROXY",
        "CC", "CFLAGS", "INCLUDE", "LIB", "SDKROOT", "CMAKE_TOOLCHAIN_FILE", "GIT_DIR", "PYTHONHOME", "PYTHONPATH",
        "JAVA_TOOL_OPTIONS", "NODE_OPTIONS", "ARDUINO_DIRECTORIES_USER", "IDF_PATH", "ZEPHYR_BASE", "GCC_EXEC_PREFIX"];
    private static readonly string[] Writable = ["TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA",
        "XDG_CACHE_HOME", "XDG_CONFIG_HOME", "DOTNET_CLI_HOME", "PYTHONPYCACHEPREFIX", "PIP_CACHE_DIR", "NUGET_PACKAGES"];
    private static string Get(string key) => Environment.GetEnvironmentVariable(key) ?? throw new InvalidOperationException(key);

    internal static void Child()
    {
        var home = Get("HOME");
        foreach (var name in Unexpected)
        {
            Check(Environment.GetEnvironmentVariable(name) is null, "filtered " + name);
        }
        Check(Get("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH") == "0" && Get("GIT_CONFIG_NOSYSTEM") == "1", "private CLI policies");
        var search = Get("PATH").Split(Path.PathSeparator);
        Check(search[0] == Path.GetDirectoryName(Environment.ProcessPath) && !search.Any(p => p.Contains("ambient-tools")), "private PATH");
        foreach (var key in Writable)
        {
            var path = Get(key);
            Check(path == home || path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal), "writable " + key);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "marker-" + key), "private");
        }
        Console.WriteLine(JsonSerializer.Serialize(new[] { home, Get("EXPLICIT_OPTION") }));
    }

    internal static async Task RunAsync(string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("需要新的隔离验收目录。");
        }
        var data = Directory.CreateDirectory(Path.Combine(output, "独立 数据")).FullName;
        var sessions = Directory.CreateDirectory(Path.Combine(data, "tool-sessions")).FullName;
        ToolWorkspace.Configure(data);
        var ambient = Directory.CreateDirectory(Path.Combine(output, "ambient-tools")).FullName;
        var names = Unexpected.Concat(Writable).Append("PATH").ToArray();
        var previous = names.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        var userPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
        var systemPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine);
        var existing = Path.Combine(sessions, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(existing);
        File.WriteAllText(existing + ".lease", "");
        var owned = Path.Combine(sessions, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(owned);
        File.WriteAllText(owned + ".lease", "StudioX.Tools/1/" + Path.GetFileName(owned) + "\0");
        try
        {
            foreach (var key in names)
            {
                Environment.SetEnvironmentVariable(key, ambient);
            }
            var options = new Dictionary<string, string> { ["EXPLICIT_OPTION"] = "tool-value" };
            var tasks = Enumerable.Range(0, 4).Select(_ => new ProcessRunner().RunAsync(new(Environment.ProcessPath!,
                ["--sandbox-child"], output, TimeSpan.FromSeconds(15), options))).ToArray();
            var homes = new HashSet<string>();
            foreach (var result in await Task.WhenAll(tasks))
            {
                Check(result.Success, result.StandardError);
                var report = JsonSerializer.Deserialize<string[]>(result.StandardOutput)!;
                Check(report[1] == "tool-value" && Path.GetDirectoryName(report[0]) == sessions && homes.Add(report[0]),
                    "concurrent workspaces");
                Check(!Directory.Exists(report[0]), "workspace cleanup");
            }
            Check(!Directory.Exists(owned) && Directory.Exists(existing), "recover abandoned sessions only");
            using (var process = ToolProcess.Launch(new ProcessStartInfo(Environment.ProcessPath!)
            {
                ArgumentList = { "--sandbox-child" },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }, options))
            {
                var stdout = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                Check(process.ExitCode == 0, await process.StandardError.ReadToEndAsync());
                Check(Directory.Exists(JsonSerializer.Deserialize<string[]>(stdout)![0]), "live protocol workspace");
            }
            try
            {
                using var bad = ToolProcess.Launch(new ProcessStartInfo(Path.Combine(output, "missing.exe")));
                throw new InvalidOperationException("missing tool accepted");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Check(Directory.EnumerateDirectories(sessions).Single() == existing && Directory.EnumerateFiles(sessions).Single() == existing + ".lease", "start failure cleanup");
            }
            var tools = new ToolsetCatalog(Path.Combine(output, "missing-toolsets"));
            File.WriteAllText(Path.Combine(ambient, "stcgal.exe"), "sentinel");
            var stc = new StcIspService(tools, Path.Combine(output, "empty-runtime"), data);
            var status = await stc.GetToolStatusAsync();
            Check(!status.Available && status.ProgrammerExecutable is null && !status.Message.Contains("python.exe"), "no PATH fallback");
            Check(names.All(key => Get(key) == ambient), "unchanged parent");
            Check(Directory.EnumerateFileSystemEntries(ambient).Count() == 1, "no host cache writes");
            Check(userPath == Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User)
                && systemPath == Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine), "persistent PATH unchanged");
        }
        finally
        {
            foreach (var (key, value) in previous)
            {
                Environment.SetEnvironmentVariable(key, value);
            }
        }
        Console.WriteLine("PASS private tool environment, session cleanup, concurrent launches, STC discovery and host PATH");
    }

    private static void Check(bool value, string description)
    {
        if (!value)
        {
            throw new InvalidOperationException(description);
        }
    }
}
