using System.Security.Cryptography;
using System.Text.Json;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

if (args is ["--py32-pack", var packRuntime, var packData, var packOutput, var packOriginal])

{
    return await Py32PackChecks.RunAsync(packRuntime, packData, packOutput, packOriginal);
}

if (args is ["--mdk-paths", var pathsRuntime, var pathsOutput])

{
    return await LegacyMdkPathChecks.RunAsync(pathsRuntime, pathsOutput);
}

if (args is ["--mdk-standalone", var standaloneRuntime, var standaloneOutput])

{
    return await LegacyMdkStandaloneChecks.RunAsync(standaloneRuntime, standaloneOutput);
}

if (args is ["--mdk-matrix", var matrixRuntime, var matrixOutput, var matrixInput, var matrixWorkers])

{
    return await LegacyMdkMatrix.RunAsync(matrixRuntime, matrixOutput, matrixInput, int.Parse(matrixWorkers));
}

if (args is ["--mdk-detached", var detachedRuntime, var detachedOutput, var detachedInput, var detachedWorkers])

{
    return await LegacyMdkMatrix.RunAsync(detachedRuntime, detachedOutput, detachedInput, int.Parse(detachedWorkers), detached: true);
}

if (args is ["--mdk-offline", var probeRuntime, var probeOutput, var detachedBuilds, var probeWorkers])

{
    return await LegacyMdkOfflineChecks.RunAsync(probeRuntime, probeOutput, detachedBuilds, int.Parse(probeWorkers));
}

if (args is ["--legacy-mdk", var mdkRuntime, var mdkOutput, .. var oldProjects] && oldProjects.Length > 0)

{
    return await LegacyMdkChecks.RunAsync(mdkRuntime, mdkOutput, oldProjects);
}

if (args is ["--vendor-regeneration", var regenerationRuntime, var regenerationOutput, .. var generated] && generated.Length > 0)

{
    return await VendorRegenerationChecks.RunAsync(regenerationRuntime, regenerationOutput, generated);
}

if (args is ["--vendor-at32", var atRuntime, var atOutput, var atTemplates])

{
    return await VendorAtChecks.RunAsync(atRuntime, atOutput, atTemplates);
}

if (args is ["--vendor-gd32", var gdRuntime, var gdData])

{
    return await VendorGdHardwareChecks.RunAsync(gdRuntime, gdData);
}

if (args is ["--vendor-build", var vendorRuntime, var vendorOutput, .. var vendorExamples] && vendorExamples.Length > 0)
{
    return await VendorBuildChecks.RunAsync(vendorRuntime, vendorOutput, vendorExamples);
}
if (args is ["--vendor-hardware", var hardwareRuntime, var hardwareData, var hardwareRoot])
{
    return await VendorHardwareChecks.RunAsync(hardwareRuntime, hardwareData, hardwareRoot);
}
if (args is ["--vendor-py32-noinit", var pyRuntime, var pyData, var pyProject, .. var archive] && archive.Length <= 1)
{
    return await VendorHardwareChecks.RunAsync(pyRuntime, pyData, pyProject, checkPuyaDriver: true, archive.SingleOrDefault());
}
if (args is ["--open-project", var openRuntime, var output, .. var examples])
{
    return await OpenProjectChecks.RunAsync(openRuntime, output, examples);
}
if (args is ["--layout", var layoutRuntime, var layoutDirectory])
{
    return await FlashLayoutChecks.RunAsync(layoutRuntime, layoutDirectory);
}
if (args is ["--guards", var guardRuntime, var guardDirectory])
{
    return await GuardChecks.RunAsync(guardRuntime, guardDirectory);
}
if (args is ["--identity", var identityRuntime, var identityDirectory])
{
    return await IdentityChecks.RunAsync(identityRuntime, identityDirectory);
}
if (args is ["--regeneration" or "--regeneration-unicode", var regenRuntime, var regenDirectory])
{
    return await RegenerationChecks.RunAsync(regenRuntime, regenDirectory, args[0] == "--regeneration-unicode");
}
if (args is ["--debug" or "--swd-mcp", var debugRuntime, var debugDirectory])
{
    return await DebugChecks.RunAsync(debugRuntime, debugDirectory, args[0] == "--swd-mcp");
}
if (args is ["--boundaries", var checkRuntime, var checkDirectory])
{
    return await BoundaryChecks.RunAsync(checkRuntime, checkDirectory);
}
// 中文 Windows 的系统代码页能表示常用汉字。加入扩展 B 区字符，避免误把 ANSI 回退当成 Unicode 支持。
var unicodeFixture = args.FirstOrDefault() switch
{
    "--unicode" => "中文 𠀀工程",
    "--unicode-basic" => "中文 工程",
    _ => null
};
if (unicodeFixture is not null)
{
    args = args[1..];
}
if (args is not [var runtime, var source, var destination, var preset])
{
    return 2;
}
var root = Path.GetFullPath(destination);
if (Directory.Exists(root))
{
    throw new InvalidOperationException("Use a new validation directory.");
}
var fixture = Path.Combine(root, unicodeFixture ?? "project with spaces");
var hashes = new Dictionary<string, string>();
void Copy(string directory)
{
    foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Fixture must not contain links.");
        }
        if (entry.Name is "build" or ".build" or ".git" or ".studiox" || entry.Name.StartsWith("cmake-build-", StringComparison.Ordinal))
        {
            continue;
        }
        if (entry is DirectoryInfo)
        {
            Copy(entry.FullName);
            continue;
        }
        var relative = Path.GetRelativePath(source, entry.FullName);
        var target = Path.Combine(fixture, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(entry.FullName, target);
        hashes[relative] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(target)));
    }
}
Copy(source);
await using var workbench = new WorkbenchService(runtime, Path.Combine(root, "user-data"));
var inspection = await workbench.CubeMx.InspectAsync(fixture);
Console.WriteLine($"Detected {inspection.Name} / {inspection.Device}: {string.Join(", ", inspection.ConfigurePresets)}");
var project = await workbench.CubeMx.ImportAsync(fixture, preset);
if ((await ProjectService.ReadAsync(fixture)) != project)
{
    throw new InvalidOperationException("Import/reopen metadata differs.");
}
var metadata = await File.ReadAllTextAsync(Path.Combine(fixture, ".studiox/project.json"));
try
{
    await workbench.CubeMx.ImportAsync(fixture, preset);
    throw new InvalidOperationException("Duplicate import overwrote metadata.");
}
catch (IOException)
{
}
if (metadata != await File.ReadAllTextAsync(Path.Combine(fixture, ".studiox/project.json")))
{
    throw new InvalidOperationException("Metadata changed.");
}
if (await workbench.Downloads.ConfigurationAsync(fixture) is not { OpenOcd.Probes.Count: 3 } configuration)
{
    throw new InvalidOperationException("STM32 download profiles missing.");
}
var main = Path.GetFullPath("Core/Src/main.c", fixture);
var build = Path.Combine(fixture, ".build");
var configured = await workbench.Builds.ConfigureAsync(fixture);
await File.WriteAllTextAsync(Path.Combine(root, "configure.log"), configured.Log);
if (!configured.Success || File.Exists(Path.Combine(build, "studiox-build-receipt.json")) || File.Exists(Path.Combine(build, inspection.Name + ".elf")))
{
    throw new InvalidOperationException("Configure failed or published firmware. " + configured.Log);
}
using (var commands = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(build, "compile_commands.json"))))
{
    if (!commands.RootElement.EnumerateArray().Any(item =>
        Path.GetFullPath(item.GetProperty("directory").GetString()!).Equals(build, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFullPath(item.GetProperty("file").GetString()!, build).Equals(main, StringComparison.OrdinalIgnoreCase)))
    {
        throw new InvalidOperationException("Compile database does not point to " + main);
    }
}
var result = await workbench.Builds.BuildAsync(fixture, new InlineProgress(Console.WriteLine));
await File.WriteAllTextAsync(Path.Combine(root, "build.log"), result.Log);
if (!result.Success)
{
    throw new InvalidOperationException(result.Log);
}
foreach (var extension in new[] { ".elf", ".bin", ".hex" })
{
    if (!result.Artifacts.Any(path => Path.GetFileName(path) == inspection.Name + extension &&
        path.StartsWith(build + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && new FileInfo(path).Length > 0))

    {
        throw new InvalidOperationException("Missing project output " + inspection.Name + extension);
    }
}
var options = configuration.Options;
var preview = await workbench.Downloads.PreviewAsync(fixture, options);
if (preview.Format != "elf" || Path.GetFileName(preview.SourceImage) != inspection.Name + ".elf" ||
    !result.Artifacts.Contains(preview.SourceImage) || result.Artifacts.Any(path => !File.Exists(path)))
{
    throw new InvalidOperationException("Download preview differs from CMake target.");
}
if (unicodeFixture is not null)
{
    var download = await workbench.Downloads.PrepareAsync(fixture, options);
    if (download.SourceImage != preview.SourceImage || Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(download.Image))) != preview.Sha256 ||
        !download.Arguments.Any(arg => arg.Contains("flash write_image erase \"firmware.elf\" 0 elf", StringComparison.Ordinal) &&
            arg.Contains("verify_image \"firmware.elf\" 0 elf", StringComparison.Ordinal)))

    {
        throw new InvalidOperationException("OpenOCD did not select the verified relative ELF snapshot.");
    }
    await OpenOcdImageChecks.RunAsync(download);
}
var text = await File.ReadAllTextAsync(main);
var init = text.IndexOf("HAL_Init();", StringComparison.Ordinal);
if (init < 0)
{
    throw new InvalidOperationException("Expected HAL_Init() in " + main);
}
if (preset == "Debug")
{
    var preparation = await HardwareDebugPreparer.PrepareAsync(fixture, workbench.Downloads);
    if (Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(preparation.Elf))) != preview.Sha256)

    {
        throw new InvalidOperationException("GDB ELF differs from download preview.");
    }
    var line = 1 + text.AsSpan(0, init).Count('\n');
    await DebugChecks.CheckLocalSymbolsAsync(preparation, line);
    await File.WriteAllTextAsync(Path.Combine(root, "local-debug.txt"), $"PASS {inspection.Device} · {Path.GetFileName(preview.SourceImage)} · {preview.Sha256} · GDB {main}:{line}, no target connection.");
}
await workbench.Intelligence.StartAsync(fixture);
var hover = await workbench.Intelligence.HoverAsync("Core/Src/main.c", text, init + 3);
await JsonStore.WriteAsync(Path.Combine(root, "hover.json"), hover);
var locations = await workbench.Intelligence.NavigateAsync("Core/Src/main.c", text, init + 3, true);
await JsonStore.WriteAsync(Path.Combine(root, "navigation.json"), locations);
if (hover is null || !locations.Any(location => location.DocumentPath.Contains("hal", StringComparison.OrdinalIgnoreCase) &&
    hashes.ContainsKey(Path.GetRelativePath(fixture, Path.GetFullPath(location.DocumentPath, fixture)))))
{
    throw new InvalidOperationException("HAL declaration/hover lookup failed: " + string.Join("\n", workbench.Intelligence.DrainLog()));
}
var completeText = text + "\nvoid studiox_completion_check(void) { HAL_GPIO_Wri }\n";
var completion = await workbench.Intelligence.CompleteAsync("Core/Src/main.c", completeText, completeText.LastIndexOf("HAL_GPIO_Wri", StringComparison.Ordinal) + "HAL_GPIO_Wri".Length);
if (!completion.Any(item => item.Label.Contains("HAL_GPIO_WritePin", StringComparison.Ordinal)))
{
    throw new InvalidOperationException("HAL completion failed: " + string.Join(", ", completion.Select(item => item.Label).Take(10)) +
        "\n" + string.Join("\n", workbench.Intelligence.DrainLog()));
}
var second = await workbench.Builds.BuildAsync(fixture, new InlineProgress(Console.WriteLine));
await File.WriteAllTextAsync(Path.Combine(root, "incremental.log"), second.Log);
if (!second.Success)
{
    throw new InvalidOperationException(second.Log);
}
if (second.Log.Contains("compiler identification", StringComparison.Ordinal))
{
    throw new InvalidOperationException("Repeated configure did not reuse the compiler cache.");
}
// Windows 启动路径可能全小写；跨会话打开后不能因编译器路径的大小写差异丢失开发环境组件。
await using (var reopened = new WorkbenchService(OperatingSystem.IsWindows() ? runtime.ToLowerInvariant() : runtime, Path.Combine(root, "user-data")))
{
    var reopenedResult = await reopened.Builds.BuildAsync(fixture);
    await File.WriteAllTextAsync(Path.Combine(root, "reopened.log"), reopenedResult.Log);
    if (!reopenedResult.Success)
    {
        throw new InvalidOperationException(reopenedResult.Log);
    }
    var repeated = await reopened.Builds.BuildAsync(fixture);
    await File.WriteAllTextAsync(Path.Combine(root, "reopened-incremental.log"), repeated.Log);
    if (!repeated.Success || repeated.Log.Contains("compiler identification", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("Lowercase runtime path broke incremental configure: " + repeated.Log);
    }
}
foreach (var (path, hash) in hashes)
{
    if (Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(fixture, path)))) != hash)
    {
        throw new InvalidOperationException("Source changed: " + path);
    }
}
await File.WriteAllTextAsync(Path.Combine(root, "result.txt"), $"PASS: {inspection.Device}, {preset}; unchanged {hashes.Count} original files; atomic duplicate rejection; reopen; configure and compile in {Path.GetFileName(fixture)}; original ELF/BIN/HEX; HAL completion, hover and declaration; incremental build; lowercase runtime/reopen/incremental build; three download profiles (no hardware access).\n");
Console.WriteLine(await File.ReadAllTextAsync(Path.Combine(root, "result.txt")));
return 0;

sealed class InlineProgress(Action<string> action) : IProgress<string>
{
    public void Report(string value) => action(value);
}
