using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

/// <summary>只在脱离 Keil 的矩阵副本准备下载、调试和本地符号。永远不启动探针服务。</summary>
internal static class LegacyMdkOfflineChecks
{
    private sealed record Build(string Id, bool Success, string Device, string Target, string ElfSha256, int DetachedFiles);
    private sealed record Probe(string Id, string Download, string Debug, string? Error = null);
    private sealed record MainLocation(string File, int Line, string Address);
    private sealed record Result(string Id, string Device, string ElfSha256, string Status, Probe[] Probes,
        MainLocation? Main, string? Error, long Milliseconds);
    private static readonly string[] Drivers = ["stlink", "cmsis-dap"];

    public static async Task<int> RunAsync(string runtime, string output, string buildsRoot, int workers)
    {
        var input = CheckedDirectory(buildsRoot);
        output = CheckedDirectory(output);
        if (workers is < 1 or > 6 || Path.Exists(output) ||
            output.StartsWith(input + Path.DirectorySeparatorChar, HostPlatform.PathComparison) ||
            File.ReadAllText(PathBoundary.Resolve(input, ".detached-matrix")) != "StudioX detached test copies v1")

        {
            throw new InvalidDataException("Use 1–6 workers, a fresh output and a detached test matrix.");
        }
        var rows = File.ReadLines(PathBoundary.Resolve(input, "results.jsonl"))
            .Select(line => JsonSerializer.Deserialize<Build>(line) ?? throw new InvalidDataException("Invalid build record."))
            .Where(b => b.Success).ToArray();
        if (rows.Length == 0 || rows.Any(b => b.DetachedFiles < 1 || b.ElfSha256 is not { Length: 64 }) ||
            rows.Select(Folder).Distinct().Count() != rows.Length)

        {
            throw new InvalidDataException("Expected distinct detached builds and ELF hashes.");
        }
        var data = Directory.CreateDirectory(Path.Combine(output, "data")).FullName;
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var results = new List<Result>();
        await Parallel.ForEachAsync(rows, new ParallelOptions { MaxDegreeOfParallelism = workers }, async (row, token) =>
        {
            var watch = Stopwatch.StartNew();
            var probes = new List<Probe>();
            MainLocation? main = null;
            Result result;
            try
            {
                // SaveOptionsAsync 只允许写入带标记的矩阵副本。路径不接受输入清单提供的绝对路径。
                var root = PathBoundary.Resolve(input, Folder(row));
                var project = await ProjectService.ReadAsync(root, token);
                if (project.Vendor is not { Generator: LegacyMdkService.Generator, CMakeTarget: { } target } vendor ||
                    vendor.TargetName != row.Target || project.DeviceId != row.Device || project.EntryFile == null ||
                    File.Exists(PathBoundary.Resolve(root, vendor.ConfigurationFile)) ||
                    !File.Exists(PathBoundary.Resolve(root, "CMakeLists.txt")))

                {
                    throw new InvalidDataException("Unexpected standalone project or MDK descriptor still present.");
                }
                var service = new OpenOcdService(catalog);
                var config = await service.ConfigurationAsync(root, token);
                var capabilities = ProjectCapabilities.For(project);
                if (!capabilities.Download && !capabilities.Debug && config == null)
                {
                    var reason = await VendorProjectService.CheckAsync(root, project, token);
                    // 同时检查底层入口。仅工具栏禁用无法保证绕过 UI 的请求也会安全拒绝。
                    await ExpectRejectionAsync("DEBUG_TARGET", () => HardwareDebugPreparer.PrepareAsync(root, service, token));
                    foreach (var id in Drivers)
                    {
                        var options = new DownloadOptions(id, 4000, "MDK_OFFLINE");
                        await ExpectRejectionAsync("DOWNLOAD_UNSUPPORTED", () => service.PrepareAsync(root, options, token));
                        probes.Add(new(id, "Unsupported", "Unsupported", "DOWNLOAD_UNSUPPORTED / DEBUG_TARGET"));
                    }
                    main = await CheckSymbolsOnlyAsync(root, output, catalog, project, target, row, token);
                    result = Finish("Unsupported", reason);
                }
                else
                {
                    if (!capabilities.Download || !capabilities.Debug || config == null)

                    {
                        throw new InvalidDataException("Probe configuration disagrees with the imported device.");
                    }
                    HardwareDebugPreparation? symbols = null;
                    foreach (var id in Drivers)
                    {
                        var prepared = false;
                        try
                        {
                            var options = new DownloadOptions(id, 4000, "MDK_OFFLINE");
                            var download = await service.PrepareAsync(root, options, token);
                            await CheckDownloadAsync(root, download, options, row, target, token);
                            prepared = true;
                            await service.SaveOptionsAsync(root, options, token);
                            var debug = await HardwareDebugPreparer.PrepareAsync(root, service, token);
                            await CheckDebugAsync(root, download, debug, token);
                            symbols ??= debug;
                            probes.Add(new(id, "Pass", "Pass"));
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            probes.Add(new(id, prepared ? "Pass" : "Failed", prepared ? "Failed" : "Skipped", ex.ToString()));
                        }
                    }
                    // 两个探针已绑定同一份 ELF，只加载一次。保留 MI 日志便于核查源码映射。
                    if (symbols != null)

                    {
                        main = await BindMainAsync(symbols with
                        {
                            LogPath = Path.Combine(output, row.Id + ".gdb.log")
                        },
                                                    project.EntryFile, token);
                    }
                    result = Finish(probes.All(p => p.Debug == "Pass") && main != null ? "Pass" : "Failed");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = Finish("Failed", ex.ToString());
            }
            lock (results)
            {
                results.Add(result);
                File.AppendAllText(Path.Combine(output, "results.jsonl"), JsonSerializer.Serialize(result) + "\n");
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} {results.Count} {row.Id} {result.Status} {result.Milliseconds} ms");
            }
            Result Finish(string status, string? error = null) =>
                new(row.Id, row.Device, row.ElfSha256, status, [.. probes], main, error, watch.ElapsedMilliseconds);
        });
        var totals = new
        {
            Projects = rows.Length,
            Passed = results.Count(r => r.Status == "Pass"),
            Failed = results.Count(r => r.Status == "Failed"),
            Unsupported = results.Count(r => r.Status == "Unsupported"),
            GdbMain = results.Count(r => r.Main != null),
            Probes = results.SelectMany(r => r.Probes).GroupBy(p => p.Id).Select(g => new
            {
                Id = g.Key,
                Download = g.Count(p => p.Download == "Pass"),
                Debug = g.Count(p => p.Debug == "Pass")
            })
        };
        var summary = JsonSerializer.Serialize(totals);
        await File.WriteAllTextAsync(Path.Combine(output, "summary.json"), summary);
        Console.WriteLine(summary);
        return totals.Failed == 0 ? 0 : 1;
    }

    private static async Task ExpectRejectionAsync(string code, Func<Task> check)
    {
        try
        {
            await check();
        }
        catch (StudioXException error) when (error.Code == code)
        {
            return;
        }
        throw new InvalidDataException("Expected rejection: " + code);
    }

    private static string CheckedDirectory(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (var part = new DirectoryInfo(full); part != null; part = part.Parent)

        {
            if (part.Attributes != (FileAttributes)(-1) && (part.Attributes & FileAttributes.ReparsePoint) != 0)

            {
                throw new IOException("Reparse point in test path: " + part.FullName);
            }
        }
        return full;
    }

    private static string Folder(Build build)
    {
        if (build.Id.Split('-') is not [var sample, var target] || sample.Length is 0 or > 12 || !sample.All(char.IsAsciiDigit) ||
            target.Length is 0 or > 3 || !target.All(char.IsAsciiDigit) || target[0] == '0')

        {
            throw new InvalidDataException("Invalid matrix ID.");
        }
        return "工程 " + (target == "1" ? sample : build.Id);
    }

    private static async Task CheckDownloadAsync(string root, DownloadPreparation download, DownloadOptions options,
        Build build, ArmCMakeTarget target, CancellationToken token)
    {
        var config = download.Configuration;
        var image = config.ImageDevice;
        var snapshot = download.Images.Single().Preview;
        var args = download.Arguments;
        var command = args[^1];
        var identify = command.IndexOf("studiox_check_target;", StringComparison.Ordinal);
        var write = command.IndexOf("flash write_image erase", StringComparison.Ordinal);
        if (config.Options != options || config.Device.Id != build.Device || image.FlashOrigin != target.FlashOrigin ||
            image.FlashBytes > target.FlashBytes || image.RamOrigin != target.RamOrigin || image.RamBytes != target.RamBytes ||
            snapshot.Address != target.FlashOrigin || snapshot.Format != "elf" || snapshot.Sha256 != build.ElfSha256 ||
            !args.Any(a => Path.GetFileName(a) == options.ProbeId + ".cfg") || !args.Contains("adapter serial \"MDK_OFFLINE\"") ||
            config.TargetScriptText == null || !args.Contains(config.TargetScriptText) || identify < 0 || write <= identify ||
            command.IndexOf("verify_image", StringComparison.Ordinal) <= write || download.BuildGuard is not { } guard)

        {
            throw new InvalidDataException("Incorrect device, ELF, probe or download sequence.");
        }
        using var lease = await guard.AcquireAsync(root, download.Image, null, token);
    }

    private static async Task CheckDebugAsync(string root, DownloadPreparation download, HardwareDebugPreparation debug,
        CancellationToken token)
    {
        var config = debug.Configuration;
        var plan = OpenOcdDebugPlanner.Create(root, config, debug.Tools, debug.Elf);
        debug.CheckSelection(download.Configuration);
        if (debug.BuildGuard is not { } guard || guard != download.BuildGuard ||
            debug.ElfSha256 != download.Images.Single().Preview.Sha256 || debug.ImageByteCount != download.ImageByteCount ||
            !plan.OpenOcdArguments.Any(a => Path.GetFileName(a) == download.Options.ProbeId + ".cfg") ||
            !plan.OpenOcdArguments.Contains(config.TargetScriptText!) || !plan.OpenOcdArguments.Contains("adapter serial \"MDK_OFFLINE\"") ||
            !plan.AttachCommands.Any(c => c.Contains("monitor studiox_check_target")) ||
            !plan.AttachCommands.Any(c => c.Contains("monitor verify_image")) || plan.AttachCommands.Any(c => c.Contains("write_image")) ||
            !plan.GdbArguments.Contains("--nx") || plan.SymbolCommands.First() != "-gdb-set auto-load off")

        {
            throw new InvalidDataException("Incorrect debug selection, script, symbols or firmware guard.");
        }
        using var lease = await guard.AcquireAsync(root, debug.Elf, null, token);
    }

    private static async Task<MainLocation> BindMainAsync(HardwareDebugPreparation symbols, string entry, CancellationToken token)
    {
        await using var gdb = await GdbProcessTransport.StartLocalAsync(symbols, token);
        var response = await InsertMainAsync(symbols.ProjectDirectory, entry, gdb.Adapter.SendAsync, token);
        var image = symbols.Configuration.ImageDevice;
        return CheckMain(symbols.ProjectDirectory, entry, response, image.FlashOrigin, image.FlashBytes);
    }

    // 仅用于本地符号验证。Windows ARM GDB 15.2 全局查找 main 会触发 CP1252 → UTF-32 转换告警。
    // 显式传入工程内的入口源码，保留完整相对路径；不改变会话字符集或 IDE 的文件行断点。
    internal static async Task<MiValue> InsertMainAsync(string root, string entry,
        Func<string, CancellationToken, Task<MiValue>> send, CancellationToken token)
    {
        if (!File.Exists(PathBoundary.Resolve(root, entry)))

        {
            throw new InvalidDataException("Missing entry source: " + entry);
        }
        token.ThrowIfCancellationRequested();
        try
        {
            return await send("-break-insert --source " + MiRecord.Quote(entry) + " --function main", token);
        }
        catch (StudioXException ex) when (ex.Code == "GDB_COMMAND")
        {
            // 旧版 GDB 可能不支持显式位置或没有保留目录。仅在命令被拒绝时回退，
            // 原始诊断保留在日志，成功响应仍须通过同一源码、行号和地址检查。
            token.ThrowIfCancellationRequested();
            return await send("-break-insert main", token);
        }
    }

    // SRAM 装载工程不能按 Flash 下载或调试。仅用已锁定的 GDB 读取 ELF，绝不伪造可用硬件配置。
    private static async Task<MainLocation> CheckSymbolsOnlyAsync(string root, string output, ToolsetCatalog catalog,
        ProjectManifest project, ArmCMakeTarget target, Build row, CancellationToken token)
    {
        var tools = await catalog.ResolveAsync(project.ToolsetId, project.ToolsetVersion, project.CompilerId, token);
        var receipt = await JsonStore.ReadAsync<BuildReceipt>(PathBoundary.Resolve(root, BuildReceipt.RelativePath), token);
        const string relative = ".build/firmware.elf";
        await using var file = File.OpenRead(PathBoundary.Resolve(root, relative));
        if (receipt.Project != project || receipt.ToolFingerprint != tools.Fingerprint ||
            receipt.Images is not [{ SymbolsPath: relative } image] || image.SymbolsSha256 != row.ElfSha256 ||
            receipt.SourceStamp != await DebugSourceStamp.ComputeAsync(root, token) ||
            Convert.ToHexString(await SHA256.HashDataAsync(file, token)) != row.ElfSha256)

        {
            throw new InvalidDataException("Stale symbols-only ELF.");
        }
        var response = await InsertMainAsync(root, project.EntryFile!, SendAsync, token);
        return CheckMain(root, project.EntryFile!, response, target.FlashOrigin, target.FlashBytes);

        async Task<MiValue> SendAsync(string command, CancellationToken cancellation)
        {
            var run = await new ProcessRunner().RunAsync(new(tools.Tool("gdb"),
                ["--nx", "--quiet", "--batch", "-iex", "set auto-load off", "-iex", "set may-call-functions off",
                    relative, "-ex", "interpreter-exec mi " + MiRecord.Quote(command)],
                root, TimeSpan.FromSeconds(30), ToolsetEnvironment.Create(tools), RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
            // Windows 批处理 GDB 返回本地代码页的绝对路径，按当前系统解码以免中文目录变成替换字符。
            {
                WriteDirectories = [],
                OutputEncoding = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(0)
            }, cancellation);
            await File.AppendAllTextAsync(Path.Combine(output, row.Id + ".gdb.log"),
                "> " + command + "\n" + run.StandardOutput + "\n" + run.StandardError + "\n", cancellation);
            var reply = run.StandardOutput.Split('\n', StringSplitOptions.TrimEntries).SingleOrDefault(line => line.StartsWith('^'));
            if (!run.Success || reply == null)
            {
                throw new InvalidDataException("Offline symbols-only GDB failed.");
            }
            // interpreter-exec 的进程退出码为 0 也可能返回 MI ^error。
            var record = MiRecord.Parse(reply);
            if (record.Class == "error")
            {
                throw new StudioXException("GDB_COMMAND", record.Data.String("msg"));
            }
            if (record.Class != "done")
            {
                throw new InvalidDataException("Unexpected GDB reply: " + reply);
            }
            return record.Data;
        }
    }

    private static MainLocation CheckMain(string root, string entry, MiValue response, uint origin, uint length)
    {
        var point = response.Get("bkpt");
        var expected = PathBoundary.Resolve(root, entry);
        if (point == null || GdbDebugAdapter.BreakpointLocation(point, "", response) is not { } location ||
            !Path.IsPathFullyQualified(location.File) || !HostPlatform.PathComparer.Equals(Path.GetFullPath(location.File), expected) ||
            !File.Exists(expected) || location.Line > File.ReadLines(expected).Count() ||
            point.String("addr") is not { } address || !address.StartsWith("0x", StringComparison.Ordinal) ||
            !uint.TryParse(address.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var pc) ||
            pc < origin || pc >= (ulong)origin + length)

        {
            throw new InvalidDataException("Cannot map main to " + expected + " at a valid firmware address.");
        }
        return new(entry, location.Line, address);
    }
}
