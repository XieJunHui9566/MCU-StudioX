using System.Diagnostics;
using System.Security.Cryptography;
using StudioX.Engine;
using StudioX.Engine.Arduino;
using StudioX.Foundation;

internal static class ArduinoBuildChecks
{
    private const string Marker = "StudioX.ArduinoValidation/compile-smoke/1";

    internal static async Task RunAsync(string evidence, string runtime, string label, string[] boards)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }
        PathBoundary.ValidateFileName(label);
        var marker = Path.Combine(evidence, "fixture.txt");
        if (Directory.Exists(evidence))
        {
            if (!File.Exists(marker) || await File.ReadAllTextAsync(marker) != Marker)

            {
                throw new IOException("Choose a fresh directory or a previous Arduino smoke fixture.");
            }
        }
        else
        {
            Directory.CreateDirectory(evidence);
            await File.WriteAllTextAsync(marker, Marker);
        }
        var log = PathBoundary.Resolve(evidence, "runs/" + label);
        if (Directory.Exists(log))
        {
            throw new IOException("Use a new run label.");
        }
        Directory.CreateDirectory(log);
        var data = PathBoundary.Resolve(evidence, "d");
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var builds = new BuildService(catalog, userDataDirectory: data);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var token = timeout.Token;
        if (boards.Length == 0)
        {
            boards = ["uno", "esp32"];
        }
        foreach (var id in boards)
        {
            var board = ArduinoBoard.Require(id);
            var name = "最小工程 " + id;
            var root = PathBoundary.Resolve(evidence, "中文测试/" + name);
            if (!Directory.Exists(root))

            {
                await new ArduinoProjectService().CreateAsync(name, id, root, token: token);
            }
            var project = await ProjectService.ReadAsync(root, token);
            if (project.Name != name || project.Arduino?.BoardId != id)

            {
                throw new InvalidDataException("Unexpected Arduino project");
            }
            var entry = PathBoundary.Resolve(root, project.EntryFile!);
            var source = await File.ReadAllBytesAsync(entry, token);
            string? approval = null;
            foreach (var phase in new[] { "first", "repeat" })
            {
                var prefix = Path.Combine(log, id + "-" + phase);
                var timer = Stopwatch.StartNew();
                using var live = new StreamWriter(prefix + ".log") { AutoFlush = true };
                var output = new InlineProgress(text => live.Write($"[{timer.ElapsedMilliseconds}] {text}\n"));
                Console.WriteLine($"{id} {phase} {DateTime.Now:T}");
                var report = await builds.BuildAsync(root, cancellationToken: token, output: output);
                var buildMs = timer.ElapsedMilliseconds;
                await File.WriteAllTextAsync(prefix + "-compile.log", report.Log, token);
                if (!report.Success || report.ExitCode != 0 || !report.Artifacts.Any(f => f.EndsWith(".elf", StringComparison.Ordinal)))

                {
                    throw new InvalidDataException("Compile failed, see " + prefix + "-compile.log");
                }
                timer.Restart();
                var preview = await builds.Arduino.PreviewAsync(root, token);
                var previewMs = timer.ElapsedMilliseconds;
                var receipt = await JsonStore.ReadAsync<ArduinoBuildReceipt>(PathBoundary.Resolve(root, ArduinoBuildReceipt.RelativePath), token);
                var bytes = await File.ReadAllBytesAsync(preview.HexPath, token);
                var sha = Convert.ToHexString(SHA256.HashData(bytes));
                var after = await File.ReadAllBytesAsync(entry, token);
                if (preview.Board != board || preview.Bytes <= 0 || preview.Bytes != bytes.Length || sha != preview.Sha256 ||
                    receipt.HexSha256 != sha || preview.ApprovalId == approval || !source.SequenceEqual(after) ||
                    board.PlatformId == "esp32" && receipt.UploadFiles is not { Count: >= 3 })

                {
                    throw new InvalidDataException("Upload preview, firmware, source or build identity mismatch.");
                }
                approval = preview.ApprovalId;
                await JsonStore.WriteAsync(prefix + ".json", new
                {
                    id,
                    board.Fqbn,
                    phase,
                    buildMs,
                    previewMs,
                    preview.Bytes,
                    preview.Sha256,
                    receipt.ToolFingerprint,
                    receipt.SourceSha256,
                    receipt.UploadFiles,
                    receipt.BuildId
                }, token);
                Console.WriteLine($"PASS {id} {phase}: build {buildMs} ms, preview {previewMs} ms, {preview.Bytes} bytes, {sha}");
            }
            var clock = Stopwatch.StartNew();
            var command = await builds.Arduino.CompilationCommandAsync(root, token);
            if (command.Arguments.Length == 0)
            {
                throw new InvalidDataException("Empty Arduino analysis command");
            }
            if (command.Arguments.Any(arg => arg.EndsWith("gcc-guard.exe", StringComparison.OrdinalIgnoreCase)))

            {
                throw new InvalidDataException("Arduino compilation database must contain the original compiler");
            }
            Console.WriteLine($"PASS {id} compilation database {clock.ElapsedMilliseconds} ms");
            await JsonStore.WriteAsync(Path.Combine(log, id + "-analysis.json"), command, token);
        }
        if (Directory.EnumerateFileSystemEntries(Path.Combine(data, "tool-sessions")).Any())

        {
            throw new IOException("Leftover tool session");
        }
    }
}
