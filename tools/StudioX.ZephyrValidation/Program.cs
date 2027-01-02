using System.Diagnostics;
using System.Security.Cryptography;
using StudioX.Application;
using StudioX.Application.Health;
using StudioX.Application.Tools;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

if (args is ["--incremental", var runtime, var packRoot, var outputRoot])
{
    await CheckIncrementalAsync(runtime, packRoot, Path.GetFullPath(outputRoot));
    Console.WriteLine("PASS Zephyr incremental validation complete; no hardware accessed");
    return;
}
if (args is ["--completion", var completionInstallation, var completionProject, var completionData])
{
    await CheckCompletionAsync(completionInstallation, completionProject, completionData);
    Console.WriteLine("PASS actual installed existing project compilation database and kernel completion");
    Console.WriteLine(typeof(BuildService).Assembly.Location);
    return;
}
if (args is ["--install-component", var archive, var installation, var installedUserData])
{
    var installedCatalog = new ToolsetCatalog(Path.Combine(installation, "runtime/toolsets"), installedUserData);
    var manager = new ToolManagementService(installedCatalog, new PackRepository(Path.Combine(installedUserData, "packs")), new RecentProjectService(installedUserData), installedUserData);
    var preview = await manager.PreviewInstallAsync(archive);
    Check(preview.Id == ZephyrDeviceCatalog.ToolsetId && preview.Version == ZephyrDeviceCatalog.ToolsetVersion, "Wrong component archive");
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(preview, JsonStore.Options));
    Console.WriteLine(await manager.InstallAsync(preview));
    Console.WriteLine("PASS installed Zephyr component through managed archive transaction");
    return;
}
if (args is ["--installed-smoke", var installed, var packArchive, var newProject])
{
    var data = Path.Combine(Path.GetDirectoryName(newProject)!, "user-data");
    var smokeRepository = new PackRepository(Path.Combine(data, "packs"));
    var pack = await smokeRepository.ImportAsync(packArchive);
    var project = await new ZephyrProjectService().CreateFromPackAsync(pack, "STM32F407ZG", "zephyr_app", newProject);
    var tools = new ToolsetCatalog(Path.Combine(installed, "runtime/toolsets"));
    var report = await new BuildService(tools, userDataDirectory: data).BuildAsync(newProject);
    Check(report.Success, "Installed build failed: " + report.LogPath + "\n" + report.Log[^Math.Min(2000, report.Log.Length)..]);
    var commands = await File.ReadAllTextAsync(Path.Combine(newProject, ".build/compile_commands.json"));
    Check(!commands.Contains("/runs/", StringComparison.Ordinal) && !commands.Contains("\\\\runs\\\\", StringComparison.Ordinal), "Analysis database references removed snapshot");
    await CheckCompletionAsync(installed, newProject, data);
    Console.WriteLine("PASS actual installed project creation, locked SDK compilation, mapped database and Zephyr completion");
    Console.WriteLine(typeof(BuildService).Assembly.Location);
    return;
}

if (args.Length < 3)
{
    throw new ArgumentException("Usage: StudioX.ZephyrValidation <pack-dir> <toolsets-dir> <new-fixture-dir> [--all-builds]\n" +
        "       StudioX.ZephyrValidation --incremental <runtime> <installed-packs-root> <new-fixture-dir>");
}
var packDirectory = Path.GetFullPath(args[0]);
var toolsets = new ToolsetCatalog(args[1]);
var fixture = Path.GetFullPath(args[2]);
if (Directory.Exists(fixture) && !args.Contains("--resume-builds"))
{
    throw new IOException("Fixture already exists; existing projects will not be overwritten.");
}
Directory.CreateDirectory(fixture);
var repository = new PackRepository(Path.Combine(fixture, "packs"));
var packs = new Dictionary<string, InstalledPack>();
var projects = new Dictionary<string, string>();
var service = new ZephyrProjectService();
foreach (var profile in ZephyrDeviceCatalog.Profiles)
{
    var directory = Path.Combine(fixture, "projects", "中文 路径", profile.DeviceId);
    if (args.Contains("--resume-builds"))
    {
        _ = await ProjectService.ReadAsync(directory);
        projects.Add(profile.DeviceId, directory);
        continue;
    }
    var line = profile.DeviceId[..9].ToLowerInvariant();
    if (!packs.TryGetValue(line, out var pack))
    {
        pack = await repository.ImportAsync(Path.Combine(packDirectory, "studiox." + line + "-0.1.3.mcupack"));
        packs.Add(line, pack);
    }
    var device = pack.Manifest.Devices.Single(d => d.Id == profile.DeviceId);
    Check(ZephyrTemplateCatalog.Templates(device).Count(t => ZephyrTemplateCatalog.IsZephyr(t)) == 1, "Missing or duplicate template: " + device.Id);
    Check(ZephyrDeviceCatalog.ForDevice(device with { FlashBytes = device.FlashBytes + 1024 }) is null, "Capacity mismatch offered a template");
    var created = await service.CreateFromPackAsync(pack, device.Id, "zephyr_app", directory);
    var opened = await ProjectService.ReadAsync(directory);
    Check(created == opened && opened.DeviceId == device.Id && !opened.Zephyr!.Experimental, "MCU identity was lost");
    Check((await ProjectDevelopmentComponents.ReadAsync(directory, opened)).Single() == ZephyrDeviceCatalog.Requirement, "Tool requirement was lost");
    Check(await service.FindBoardDevicetreeAsync(directory, opened) == opened.Zephyr!.Devicetree, "Board DTS navigation failed");
    projects.Add(profile.DeviceId, directory);
}
Console.WriteLine($"PASS create/open/template/identity for {projects.Count} devices");

var first = projects["STM32F407ZG"];
var original = await ProjectService.ReadAsync(first);
await JsonStore.WriteAsync(Path.Combine(first, ".studiox/project.json"), original with { Zephyr = original.Zephyr! with { BoardTarget = "black_f407zg_pro" } });
await RejectAsync(() => ProjectService.ReadAsync(first), "PROJECT_ZEPHYR_SETTINGS");
await JsonStore.WriteAsync(Path.Combine(first, ".studiox/project.json"), original);
var devicePath = Path.Combine(first, ".studiox/zephyr-device.json");
var savedDevice = await JsonStore.ReadAsync<DeviceDefinition>(devicePath);
await JsonStore.WriteAsync(devicePath, savedDevice with { RamBytes = savedDevice.RamBytes + 1024 });
await RejectAsync(() => ProjectService.ReadAsync(first), "PROJECT_ZEPHYR_DEVICE");
await JsonStore.WriteAsync(devicePath, savedDevice);
Console.WriteLine("PASS reject changed board / capacity");

var builds = new BuildService(toolsets, userDataDirectory: Path.Combine(fixture, "user-data"));
var health = await new ProjectHealthService(toolsets, builds).InspectAsync(first);
Check(health.CanBuild, "New Zephyr project health blocks compilation: " + health.Summary);
IEnumerable<ZephyrDeviceProfile> targets = args.Contains("--all-builds")
    ? ZephyrDeviceCatalog.Profiles.GroupBy(p => (p.SocConfig, p.Dtsi)).Select(g => g.First())
    : ZephyrDeviceCatalog.Profiles.Where(p => p.DeviceId is "STM32F407ZG" or "STM32F103C8");
var resolved = await toolsets.ResolveAsync(ZephyrDeviceCatalog.ToolsetId, ZephyrDeviceCatalog.ToolsetVersion, ZephyrDeviceCatalog.CompilerId);
var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (profile, token) =>
{
    Console.WriteLine("BUILD " + profile.DeviceId);
    var directory = projects[profile.DeviceId];
    if (args.Contains("--skip-completed") && File.Exists(Path.Combine(directory, ".build/zephyr/zephyr.elf")))
    {
        Console.WriteLine("PASS previous real compile " + profile.DeviceId);
        return;
    }
    var manifest = await ProjectService.ReadAsync(directory, token);
    var report = await new StudioX.Engine.Zephyr.ZephyrBuildService(Path.Combine(fixture, "user-data"))
        .ExecuteAsync(directory, manifest, resolved, false, null, token);
    if (!report.Success)
    {
        failures.Enqueue(profile.DeviceId + " / " + report.LogPath);
        Console.WriteLine("FAIL real compile " + profile.DeviceId + " / " + report.LogPath);
        return;
    }
    Check(report.Artifacts.Any(p => p.EndsWith(".elf", StringComparison.Ordinal)) && File.Exists(Path.Combine(directory, ".build/zephyr/zephyr.dts")), "Missing build outputs");
    Console.WriteLine("PASS real compile " + profile.DeviceId);
});
Check(failures.IsEmpty, "Build failures: " + string.Join("; ", failures));
var sourceFile = Path.Combine(first, "src/main.c");
var originalSource = await File.ReadAllTextAsync(sourceFile);
await File.AppendAllTextAsync(sourceFile, "\n#error expected_validation_failure\n");
BuildReport failure;
try
{
    failure = await builds.BuildAsync(first);
}
finally
{
    await File.WriteAllTextAsync(sourceFile, originalSource);
}
Check(!failure.Success && failure.Log.Contains("expected_validation_failure", StringComparison.Ordinal), "Raw compiler failure was lost");
Check(!File.Exists(Path.Combine(first, ".build/zephyr/zephyr.elf")), "Failed build left a stale ELF");
Console.WriteLine("PASS raw diagnostics and invalidated outputs after failed build");
Console.WriteLine("PASS Zephyr validation complete; no hardware accessed");

static void Check(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static async Task CheckIncrementalAsync(string runtime, string packRoot, string output)
{
    Check(!Path.Exists(output), "Incremental fixture must be a new directory: " + output);
    var packs = await new PackRepository(packRoot).ListCatalogVersionsAsync("studiox.stm32f407");
    var pack = packs.Single(p => p.Manifest.Version == "0.1.3");
    var root = Path.Combine(output, "中文 工程");
    var project = await new ZephyrProjectService().CreateFromPackAsync(pack, "STM32F407ZG", "zephyr_app", root);
    var data = Path.Combine(output, "data");
    var builds = new BuildService(new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data), userDataDirectory: data);
    var published = Path.Combine(root, ".build/zephyr");
    var database = Path.Combine(root, ".build/compile_commands.json");
    var timings = Path.Combine(output, "timings.tsv");
    await File.WriteAllTextAsync(timings, "stage\tmilliseconds\tsuccess\tconfigured\tobjects\tapp_main\tkernel\telf_sha256\n");

    var first = await BuildAsync("01-first", initial: true);
    var warm = await BuildAsync("02-unchanged", unchanged: true);
    Check(first == warm, "Unchanged rebuild produced a different ELF");

    var main = Path.Combine(root, "src/main.c");
    var original = await File.ReadAllTextAsync(main);
    Check(original.Contains("K_MSEC(1000)", StringComparison.Ordinal), "Expected the template sleep interval");
    await File.WriteAllTextAsync(main, original.Replace("K_MSEC(1000)", "K_MSEC(2000)", StringComparison.Ordinal));
    Check(await BuildAsync("03-source", appOnly: true) != warm, "Source edit did not change the ELF");

    var header = Path.Combine(root, "src/delay.h");
    var withHeader = "#include \"delay.h\"\n" + original.Replace("K_MSEC(1000)", "K_MSEC(APP_DELAY)", StringComparison.Ordinal);
    await File.WriteAllTextAsync(header, "#define APP_DELAY 3000\n");
    await File.WriteAllTextAsync(main, withHeader);
    var beforeHeader = await BuildAsync("04-add-header");
    // 上游同步器可能保留时间戳。保持字节数和时间戳不变，验证私有源码副本仍按内容更新。
    var previous = new FileInfo(header);
    var size = previous.Length;
    var modified = previous.LastWriteTimeUtc;
    await File.WriteAllTextAsync(header, "#define APP_DELAY 4000\n");
    File.SetLastWriteTimeUtc(header, modified);
    previous.Refresh();
    Check(previous.Length == size && previous.LastWriteTimeUtc == modified, "Header test did not preserve metadata");
    Check(await BuildAsync("05-header", appOnly: true) != beforeHeader, "Header edit did not change the ELF");

    var config = Path.Combine(root, "prj.conf");
    var settings = await File.ReadAllTextAsync(config);
    const string oldStack = "CONFIG_MAIN_STACK_SIZE=1024", newStack = "CONFIG_MAIN_STACK_SIZE=1536";
    Check(settings.Contains(oldStack, StringComparison.Ordinal), "Unexpected template main stack size");
    await File.WriteAllTextAsync(config, settings.Replace(oldStack, newStack, StringComparison.Ordinal));
    await BuildAsync("06-config");
    Check(File.ReadLines(Path.Combine(published, ".config")).Contains(newStack), "Updated Kconfig value was not published");

    await File.AppendAllTextAsync(main, "\n#error expected_incremental_failure\n");
    try
    {
        await BuildAsync("07-error", expectError: true);
    }
    finally
    {
        await File.WriteAllTextAsync(main, withHeader);
    }
    await BuildAsync("08-recovery");
    Check(File.ReadLines(Path.Combine(published, ".config")).Contains(newStack), "Recovery lost Kconfig changes");
    var plan = await builds.PreviewConfigurationResetAsync(root);
    Check(plan.Entries.Count == 1 && plan.Entries[0].RelativePath == ".build/zephyr/.studiox-cache",
        "Zephyr reset must only move the pairing marker");
    var backup = await builds.ResetConfigurationCacheAsync(plan);
    Check(File.Exists(Path.Combine(backup, "zephyr/.studiox-cache")) &&
        File.Exists(Path.Combine(published, "zephyr.elf")) && (await builds.PreviewConfigurationResetAsync(root)).Entries.Count == 0,
        "Zephyr reset failed to preserve firmware or back up the marker");

    async Task<string> BuildAsync(string stage, bool initial = false, bool unchanged = false, bool appOnly = false, bool expectError = false)
    {
        Console.WriteLine("BUILD " + stage);
        var log = Path.Combine(output, stage + ".log");
        var timer = Stopwatch.StartNew();
        BuildReport result;
        try
        {
            result = await builds.BuildAsync(root);
        }
        catch (Exception error)
        {
            timer.Stop();
            var raw = Path.Combine(published, "build.log");
            if (File.Exists(raw))
            {
                File.Copy(raw, log);
            }
            await File.AppendAllTextAsync(log, Environment.NewLine + error);
            await File.AppendAllTextAsync(timings, $"{stage}\t{timer.ElapsedMilliseconds}\texception\n");
            throw;
        }
        timer.Stop();
        File.Copy(result.LogPath!, log);
        var objects = result.Log.Replace('\\', '/').Split('\n').Where(line =>
            line.Contains("Building ", StringComparison.Ordinal) && line.Contains(" object ", StringComparison.Ordinal)).ToArray();
        var app = objects.Count(line => line.Contains("/app.dir/src/main.c.", StringComparison.Ordinal));
        var kernel = objects.Count(line => line.Contains("zephyr/kernel/", StringComparison.Ordinal));
        var configured = result.Log.Contains("Configuring done", StringComparison.Ordinal);
        var elf = Path.Combine(published, "zephyr.elf");
        var digest = File.Exists(elf) ? Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(elf))) : "";
        var row = $"{stage}\t{timer.ElapsedMilliseconds}\t{result.Success}\t{configured}\t{objects.Length}\t{app}\t{kernel}\t{digest}";
        await File.AppendAllTextAsync(timings, row + "\n");
        Console.WriteLine(row);
        if (expectError)
        {
            Check(!result.Success && !result.TimedOut && result.Log.Contains("expected_incremental_failure", StringComparison.Ordinal),
                "Expected compiler diagnostic missing: " + log);
            Check(!File.Exists(database) && !Directory.EnumerateFiles(published).Any(path =>
                Path.GetExtension(path) is ".elf" or ".bin" or ".hex" or ".map"), "Failure left stale outputs");
        }
        else
        {
            Check(result.Success, "Build failed: " + log);
            await builds.RequireCurrentArtifactsAsync(root, project, result);
            Check(File.Exists(database) && File.Exists(Path.Combine(published, "zephyr.dts")), "Missing analysis or DTS output");
            if (initial)
            {
                Check(configured && app == 1 && kernel > 0, "Expected a full first build: " + log);
            }
            if (unchanged)
            {
                Check(!configured && objects.Length == 0, "Unchanged project reconfigured or recompiled: " + log);
            }
            if (appOnly)
            {
                Check(app == 1 && kernel == 0, "Expected only the application to change: " + log);
            }
        }
        return digest;
    }
}

static async Task CheckCompletionAsync(string installation, string project, string data)
{
    await using var intelligence = new StudioX.Application.CodeIntelligence.CodeIntelligenceService(Path.Combine(installation, "runtime"), data);
    await intelligence.StartAsync(project);
    Check(intelligence.IsReady, "Installed C/C++ language service did not start");
    var text = (await File.ReadAllTextAsync(Path.Combine(project, "src/main.c")))
        .Replace("k_sleep(K_MSEC(1000));", "k_s", StringComparison.Ordinal);
    IReadOnlyList<StudioX.Application.CodeIntelligence.CodeSuggestion> suggestions = [];
    for (var attempt = 0; attempt < 10; attempt++)
    {
        suggestions = await intelligence.CompleteAsync("src/main.c", text, text.IndexOf("k_s", StringComparison.Ordinal) + 3);
        if (suggestions.Any(s => s.FilterText.Contains("k_sleep", StringComparison.Ordinal)))
        {
            break;
        }
        await Task.Delay(500);
    }
    Console.WriteLine("Completions: " + string.Join(" | ", suggestions.Take(30).Select(s => s.Label + " / " + s.FilterText)));
    await intelligence.FlushAnalysisLogAsync();
    Check(suggestions.Any(s => s.Label.Contains("k_sleep", StringComparison.Ordinal) || s.FilterText.Contains("k_sleep", StringComparison.Ordinal)),
        "Zephyr kernel completion missing; " + intelligence.AnalysisLogPath);
    Console.WriteLine("PASS actual installed Zephyr kernel completion");
}

static async Task RejectAsync(Func<Task<ProjectManifest>> action, string code)
{
    try
    {
        _ = await action();
    }
    catch (StudioXException error) when (error.Code == code)
    {
        return;
    }
    throw new InvalidOperationException("Expected rejection: " + code);
}
