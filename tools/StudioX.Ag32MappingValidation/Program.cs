using System.Security.Cryptography;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

if (args is ["--ip-layouts", var layoutTools, var layoutProject])
{
    var layoutRoot = Path.GetFullPath(layoutProject);
    var layoutCatalog = new ToolsetCatalog(Path.GetFullPath(layoutTools));
    var layoutPlan = await new Ag32PinPlanService(layoutCatalog).ReadAsync(layoutRoot);
    if (layoutPlan.Clocks.SysMhz != 200 || layoutPlan.Interconnect?.Ips is not { Length: > 0 } layoutIps)

    {
        throw new InvalidDataException("Use a 200 MHz AG32 soft IP verification project.");
    }
    var layoutBuilder = new StudioX.Engine.Hdl.Ag32NativeBuildService(layoutCatalog) { CompareAllLayouts = true };
    var layoutResult = await layoutBuilder.BuildAsync(layoutRoot);
    if (!layoutResult.Success)
    {
        throw new InvalidDataException(layoutResult.Log);
    }
    await layoutBuilder.RequireImageAsync(layoutRoot);
    await FabricChecks.CheckFirstPassAsync(layoutRoot, Ag32RegisterBank.UsesStore(layoutIps) ? layoutPlan.Clocks.BusMhz : null,
        StudioX.Engine.Hdl.Ag32NativeBuildService.HighEffort(layoutIps));
    return;
}

if (args is ["--check-ip-package", var packageTools, var referenceProject, var manifestPath])
{
    var package = await Ag32IpPackage.ImportAsync(manifestPath);
    var count = await Ag32IpSelfTest.CheckPackageAsync(new ToolsetCatalog(Path.GetFullPath(packageTools)),
        Path.GetFullPath(referenceProject), package, new ImmediateProgress(Console.WriteLine));
    Console.WriteLine($"PASS {package.Descriptor.Id} · {count} configurations");
    return;
}

if (args is ["--library-ip", var libraryTools, var libraryRoot, .. var libraryNames])
{
    await LibraryIpChecks.RunAsync(libraryTools, libraryRoot, libraryNames);
    return;
}

if (args is ["--open-ip", var openTools, var openOut, var openPack, .. var openOptions])
{
    await OpenIpChecks.RunAsync(openTools, openOut, openPack, openOptions);
    return;
}

if (args is ["--ip-fabric", var fabricTools, var fabricOut, var fabricPack, .. var fabricOptions])
{
    await FabricChecks.RunAsync(fabricTools, fabricOut, fabricPack, fabricOptions);
    return;
}
if (args is ["--verify-fabric-layouts", var verifyTools, var verifyProject])
{
    var verifyRoot = Path.GetFullPath(verifyProject);
    await new StudioX.Engine.Hdl.Ag32NativeBuildService(new ToolsetCatalog(Path.GetFullPath(verifyTools))).RequireImageAsync(verifyRoot);
    await FabricChecks.CheckLayoutsAsync(verifyRoot);
    return;
}

if (args is ["--one-wire-hold", var holdTools, var holdProject])
{
    await OneWireChecks.CheckHoldAsync(holdTools, holdProject);
    return;
}

if (args is ["--one-wire-driver", var driverTools])
{
    await OneWireChecks.CheckDriverAsync(driverTools);
    return;
}

if (args is ["--one-wire", var wireTools, var wireOut, var wirePack, .. var wireOptions])
{
    await OneWireChecks.RunAsync(wireTools, wireOut, wirePack, wireOptions);
    return;
}

if (args is ["--routed-ip", var routeTools, var routedExample])
{
    await RoutedIpChecks.RunAsync(routeTools, routedExample);
    return;
}

if (args is ["--check-current-ip", var currentTools, .. var examples] && examples.Length != 0)
{
    var tools = new ToolsetCatalog(Path.GetFullPath(currentTools));
    var planner = new Ag32PinPlanService(tools);
    var native = new StudioX.Engine.Hdl.Ag32NativeBuildService(tools);
    foreach (var example in examples)
    {
        var exampleRoot = Path.GetFullPath(example);
        var snapshot = await planner.ReadAsync(exampleRoot);
        if (!snapshot.CanEdit || snapshot.Interconnect is not { NeedsIpRefresh: false, Ips.Length: > 0 })

        {
            throw new InvalidOperationException($"生成区与当前模板不一致：{exampleRoot}");
        }
        await native.RequireImageAsync(exampleRoot);
        Console.WriteLine("PASS current templates and image receipt " + exampleRoot);
    }
    return;
}

if (args is ["--check-pwm-upgrade" or "--check-ip-upgrade", var upgradeTools, var prior, var scratch])
{
    await SerialIpChecks.CheckUpgradeAsync(upgradeTools, prior, scratch, args[0] == "--check-pwm-upgrade");
    return;
}

if (args is ["--serial-ip", var serialTools, var serialOutput, var serialPack, .. var serialOptions])
{
    await SerialIpChecks.RunAsync(serialTools, serialOutput, serialPack, serialOptions);
    return;
}

if (args is ["--motion-ip", var motionTools, var motionOutput, var motionPack, .. var motionOptions])
{
    await MotionIpChecks.RunAsync(motionTools, motionOutput, motionPack, motionOptions);
    return;
}

if (args is ["--soft-ip", var ipTools, var ipOutput, var ipPack, .. var ipOptions])
{
    await SoftIpChecks.RunAsync(ipTools, ipOutput, ipPack, ipOptions.Contains("--build"));
    return;
}

if (args is ["--interconnect", var linkTools, var linkOutput, var linkPack, .. var options])
{
    await InterconnectChecks.RunAsync(linkTools, linkOutput, linkPack, options.Contains("--build"));
    return;
}

if (args is ["--offline-supra", var supraTools, var supraOutput, var supraPack])
{
    await OfflineSupraChecks.RunAsync(supraTools, supraOutput, supraPack);
    return;
}

if (args is ["--offline-ve", var veTools, var veOutput, var vePack])
{
    await OfflineVeChecks.RunAsync(veTools, veOutput, vePack);
    return;
}

if (args is ["--build-preflight", var preflightTools, var preflightOutput, var preflightPack])
{
    await BuildPreflightChecks.RunAsync(preflightTools, preflightOutput, preflightPack);
    return;
}

if (args is ["--timing-modes", var modeTools, var modeOutput, var modePack])
{
    await TimingModeProjectChecks.RunAsync(modeTools, modeOutput, modePack);
    return;
}

if (args is ["--constrained-projects", var constrainedTools, var constrainedOutput, var constrainedPack])
{
    await ConstrainedProjectChecks.RunAsync(constrainedTools, constrainedOutput, constrainedPack);
    return;
}

if (args is ["--constraint-guards"])
{
    ConstrainedGuardChecks.Run();
    await RouteSelectionChecks.RunAsync();
    await LogicSelectionChecks.RunAsync();
    return;
}

if (args is ["--logic-map", var logicTools, var logicOutput, var logicResources])
{
    await RouteSelectionChecks.RunAsync();
    await LogicSelectionChecks.RunAsync();
    await LogicMapChecks.RunAsync(logicTools, logicOutput, logicResources);
    return;
}

if (args is ["--logic-projects", var projectTools, var projectOutput, var projectPack])
{
    await LogicProjectChecks.RunAsync(projectTools, projectOutput, projectPack);
    return;
}

if (args is ["--counter-projects", var counterTools, var counterOutput, var counterPack])
{
    await CounterProjectChecks.RunAsync(counterTools, counterOutput, counterPack);
    return;
}

if (args is ["--increment-map", var incTools, var incOutput, var incMap])
{
    await RouteSelectionChecks.RunAsync();
    await IncrementMapChecks.RunAsync(incTools, incOutput, incMap);
    await CounterMapChecks.RunAsync(incTools, Path.Combine(incOutput, "counter"), incMap);
    return;
}

if (args is ["--verilog-check", var verilogTools, var verilogOutput, var verilogPack])
{
    await VerilogSyntaxChecks.RunAsync(verilogTools, verilogOutput, verilogPack);
    return;
}

if (args is ["--rtos-templates", var rtosTools, var rtosOutput, var rtosPacks])
{
    await RtosTemplateChecks.RunAsync(rtosTools, rtosOutput, rtosPacks);
    return;
}

if (args is ["--gpio-electrical", var gpioTools, var gpioOutput, var gpioPack])
{
    await GpioElectricalChecks.RunAsync(gpioTools, gpioOutput, gpioPack);
    return;
}

if (args.Length is < 3 or > 4)
{
    throw new ArgumentException("Usage: <toolset root> <new validation output directory> <AG32 mcupack> [private license directory]");
}
var toolsets = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[1]);
var archive = Path.GetFullPath(args[2]);
if (Directory.Exists(output))
{
    throw new IOException("Validation output must be new.");
}
Directory.CreateDirectory(output);
ToolWorkspace.Configure(Path.Combine(output, "data"));
var root = Path.Combine(output, "中文工程 with spaces");
// 使用真实格式 1 器件包生成夹具，确保容量、厂商和工具锁定也接受与产品相同的身份检查。
var pack = await new PackRepository(Path.Combine(output, "repository")).ImportAsync(archive);
var project = await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "mapping_test", root);
var source = Path.Combine(root, "logic/pins.ve");
var catalog = new ToolsetCatalog(toolsets);
var licenseSource = new Ag32PinMappingBuildService(catalog, args.Length > 3 ? args[3] : null);
var service = new Ag32PinMappingBuildService(catalog, Path.Combine(licenseSource.LicenseDirectory, "validation", Guid.NewGuid().ToString("N")));
await service.ImportLicenseAsync(Path.Combine(licenseSource.LicenseDirectory, "license.txt"));
var checks = new List<string>();
void Check(bool value, string name)
{
    if (!value)
    {
        throw new InvalidOperationException(name);
    }
    checks.Add(name);
    Console.WriteLine("PASS " + name);
}
async Task Reject(Func<Task> action, string code, string name)
{
    try
    {
        await action();
        throw new InvalidOperationException("Expected rejection: " + name);
    }
    catch (StudioXException ex) when (ex.Code == code)
    {
        Check(true, name);
    }
}
Check(service.LicenseConfigured, "Private vendor license configured; credentials never printed");
await File.WriteAllTextAsync(source, "# no active mapping\n");
await Reject(async () => await service.BuildAsync(root), "AG32_MAPPING_EMPTY", "Empty VE does not download defaults");
await File.WriteAllTextAsync(source, "GPIO4_4 PIN_1\n");
await Reject(async () => await service.BuildAsync(root), "AG32_MAPPING_PIN", "Fixed supply pin rejected");
await File.WriteAllTextAsync(source, "GPIO4_4 PIN_49\n");
await Reject(async () => await service.BuildAsync(root), "AG32_MAPPING_PIN", "Wrong package pin rejected");
await File.WriteAllTextAsync(source, "SYSCLK 200\nBUSCLK 100\nHSECLK 8\nGPIO4_4 PIN_21\n");
var first = await service.BuildAsync(root);
Check(first.Success && first.ExitCode == 0, "Real VE converter and Supra compile PIN_21 without Quartus");
var firstImage = await service.ValidateBuiltAsync(root);
var timingPath = Path.Combine(root, ".build/ag32-mapping/studiox-timing.json");
using (var timing = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(timingPath)))
{
    Check(timing.RootElement.GetProperty("covered").GetInt32() == timing.RootElement.GetProperty("total").GetInt32() &&
        timing.RootElement.GetProperty("worstSetupSlackNs").GetDecimal() >= 0,
        "Actual bidirectional GPIO and internal clock paths have full coverage and nonnegative setup slack");
}
Check(!first.Log.Contains("Warn:", StringComparison.Ordinal), "Real GPIO mapping compilation has no Supra warnings");
var setupPath = Path.Combine(root, ".build/ag32-mapping/logic_db/setup_summary.rpt.gz");
var setupBytes = await File.ReadAllBytesAsync(setupPath);
string setupText;
using (var stream = new System.IO.Compression.GZipStream(new MemoryStream(setupBytes), System.IO.Compression.CompressionMode.Decompress))
{
    using (var reader = new StreamReader(stream))
    {
        setupText = await reader.ReadToEndAsync();
    }
}
async Task ReplaceSetup(string value)
{
    await using var file = File.Create(setupPath);
    await using var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Optimal);
    await gzip.WriteAsync(System.Text.Encoding.UTF8.GetBytes(value));
}
await ReplaceSetup(System.Text.RegularExpressions.Regex.Replace(setupText, @"(?m)^(Setup\s+)[0-9.]+,", "${1}-0.001,"));
await Reject(() => service.ValidateBuiltAsync(root), "AG32_MAPPING_TIMING", "Negative timing slack cannot be accepted even with a successful old tool exit code");
await ReplaceSetup(setupText + "\n# modified evidence\n");
await Reject(() => service.ValidateBuiltAsync(root), "AG32_MAPPING_ROUTING", "Timing evidence is bound to the downloadable image receipt");
await File.WriteAllBytesAsync(setupPath, setupBytes);
File.Copy(timingPath, Path.Combine(output, "pin21-timing.json"));
File.Copy(Path.Combine(root, ".build/ag32-mapping/coverage.rpt"), Path.Combine(output, "pin21-coverage.rpt"));
var actualIoPath = Path.Combine(root, ".build/ag32-mapping/logic_db/io.asf");
var actualRoutedPath = Path.Combine(root, ".build/ag32-mapping/pins_routed.v");
Check((await File.ReadAllTextAsync(actualIoPath)).Contains("set_location_assignment -to GPIO4_4 PIN_21"), "Supra final IO placement binds GPIO4_4 to PIN_21");
Check((await File.ReadAllTextAsync(actualRoutedPath)).Contains(".padio(GPIO4_4)"), "Routed netlist connects actual IO buffer to GPIO4_4");
foreach (var (path, name) in new[] { (actualIoPath, "pin21-io.asf"), (actualRoutedPath, "pin21-routed.v"), (first.LogPath, "pin21-build.log") })
{
    File.Copy(path, Path.Combine(output, name));
}
Check(firstImage.ByteCount is > 0 and <= 102400 && firstImage.FlashAddress == 0x80027000, "Image within reserved logic region");
Check((await service.InspectAsync(root)).ReceiptCurrent, "Successful receipt available");
var timestamp = File.GetLastWriteTimeUtc(source);
await File.WriteAllTextAsync(source, "SYSCLK 200\nBUSCLK 100\nHSECLK 8\nGPIO4_4 PIN_2\n");
File.SetLastWriteTimeUtc(source, timestamp);
await Reject(async () => await service.ValidateBuiltAsync(root), "AG32_MAPPING_STALE", "VE content hash rejects old BIN despite restored timestamp");
var second = await service.BuildAsync(root);
var secondImage = await service.RequireImageAsync(root);
Check(second.Success && firstImage.Sha256 != secondImage.Sha256, "PIN_21 to PIN_2 changes actual generated bitstream");
Check((await File.ReadAllTextAsync(actualIoPath)).Contains("set_location_assignment -to GPIO4_4 PIN_2"), "Supra final IO placement binds GPIO4_4 to PIN_2");
Check(!second.Log.Contains("is not assigned, placed at pin", StringComparison.Ordinal), "Compiler has no unconstrained auto-placed IO");
foreach (var (path, name) in new[] { (actualIoPath, "pin2-io.asf"), (actualRoutedPath, "pin2-routed.v"), (second.LogPath, "pin2-build.log") })
{
    File.Copy(path, Path.Combine(output, name));
}
Check((await File.ReadAllTextAsync(Path.Combine(root, ".build/ag32-mapping/pins.vex"))).Contains("PIN_2"), "Generated VEX contains chosen package mapping");
var originalBin = await File.ReadAllBytesAsync(secondImage.Path);
await File.WriteAllBytesAsync(secondImage.Path, [0x00]);
await Reject(async () => await service.ValidateBuiltAsync(root), "AG32_MAPPING_IMAGE", "Tampered bitstream rejected");
await File.WriteAllBytesAsync(secondImage.Path, originalBin);
Check((await service.ValidateBuiltAsync(root)).Sha256 == secondImage.Sha256, "Matching bitstream restores receipt");
var originalIo = await File.ReadAllTextAsync(actualIoPath);
await File.WriteAllTextAsync(actualIoPath, originalIo.Replace("GPIO4_4 PIN_2", "GPIO4_4 PIN_37", StringComparison.Ordinal));
await Reject(async () => await service.ValidateBuiltAsync(root), "AG32_MAPPING_ROUTING", "Unconstrained or mismatched actual placement evidence rejected");
await File.WriteAllTextAsync(actualIoPath, originalIo);
var receiptPath = Path.Combine(root, ".build/ag32-mapping/studiox-mapping-receipt.json");
var receiptText = await File.ReadAllTextAsync(receiptPath);
await File.WriteAllTextAsync(receiptPath, receiptText.Replace("\"formatVersion\": 2", "\"formatVersion\": 1", StringComparison.Ordinal));
await Reject(async () => await service.ValidateBuiltAsync(root), "AG32_MAPPING_STALE", "Old receipt without physical routing evidence rejected");
await File.WriteAllTextAsync(receiptPath, receiptText);
var actualSdcPath = Path.Combine(root, ".build/ag32-mapping/studiox-clocks.sdc");
var sdcText = await File.ReadAllTextAsync(actualSdcPath);
Check(sdcText.Contains("get_pins -exact {rv32|gpio4_io_in[4]}") && sdcText.Contains("get_pins -exact {rv32|gpio4_io_out_data[4]}") &&
    !sdcText.Contains("set_false_path", StringComparison.Ordinal), "Exact input/output GPIO endpoints receive measurable budgets without blanket false paths");
await File.WriteAllTextAsync(actualSdcPath, sdcText.Replace("] 10\n", "] 1000\n", StringComparison.Ordinal));
await Reject(() => service.ValidateBuiltAsync(root), "AG32_MAPPING_CLOCK", "Relaxed generated routing budgets are rejected");
await File.WriteAllTextAsync(actualSdcPath, sdcText);
Check(sdcText.Contains("create_clock -name PIN_HSE -period 125 "), "HSE 8 MHz receives accurate 125 ns input timing");
await File.WriteAllTextAsync(actualSdcPath, sdcText.Replace("PIN_HSE -period 125", "PIN_HSE -period 50", StringComparison.Ordinal));
await Reject(async () => await service.ValidateBuiltAsync(root), "AG32_MAPPING_CLOCK", "Incorrect 20 MHz input timing rejected");
await File.WriteAllTextAsync(actualSdcPath, sdcText);
var routedText = await File.ReadAllTextAsync(actualRoutedPath);
var changedRouted = System.Text.RegularExpressions.Regex.Replace(routedText, @"(defparam pll_inst\.CLKIN_HIGH\s*=\s*)8'b[01]+", "${1}8'b00000001");
Check(changedRouted != routedText, "Divider tamper fixture changes actual numeric bitfield");
await File.WriteAllTextAsync(actualRoutedPath, changedRouted);
await Reject(async () => await service.ValidateBuiltAsync(root), "AG32_MAPPING_CLOCK", "Changed final PLL divider bitfield rejected");
await File.WriteAllTextAsync(actualRoutedPath, routedText);
await File.WriteAllTextAsync(source, "SYSCLK 160\nBUSCLK 80\nHSECLK 8\nGPIO4_4 PIN_2\n");
var clock160 = await service.BuildAsync(root);
Check(clock160.Success && clock160.Log.Contains("50 项数字位参数"), "160/80 MHz design preserves all 50 final PLL divider fields");
Check((await File.ReadAllTextAsync(Path.Combine(root, ".build/ag32-mapping/pins.hx"))).Contains("BOARD_PLL_FREQUENCY 160000000"), "Generated clock target follows explicit VE frequency");
var clock160Sdc = await File.ReadAllTextAsync(actualSdcPath);
Check(clock160Sdc.Contains("] 12.5\n") && clock160Sdc.Contains("] 6.25\n"), "160/80 MHz automatically regenerates 6.25/12.5 ns routing budgets");
foreach (var (path, name) in new[] { (actualRoutedPath, "clock160-routed.v"), (actualSdcPath, "clock160.sdc"),
    (Path.Combine(root, ".build/ag32-mapping/pins.hx"), "clock160.hx"), (clock160.LogPath, "clock160-build.log") })
{
    File.Copy(path, Path.Combine(output, name));
}
await File.WriteAllTextAsync(source, "SYSCLK 248\nBUSCLK 248\nHSECLK 8\nGPIO4_4 PIN_2\n");
await Reject(() => service.BuildAsync(root), "AG32_MAPPING_TIMING", "Actual Supra negative slack at a tight routing budget prevents a successful build receipt");
Check(!File.Exists(secondImage.Path), "Timing failure leaves no downloadable mapping image");
Check(!File.Exists(timingPath), "Timing failure removes the previous successful timing summary while preserving raw diagnostics");
var noLicense = new Ag32PinMappingBuildService(catalog, Path.Combine(Path.GetTempPath(), "StudioX-mapping-validation-no-license-" + Guid.NewGuid().ToString("N")));
await Reject(async () => await noLicense.BuildAsync(root), "AG32_MAPPING_LICENSE", "Missing license reports cause and invalidates old receipt");
Check(!File.Exists(secondImage.Path), "Failed mapping build removes obsolete BIN");
await Reject(async () => await service.ValidateBuiltAsync(root), "AG32_MAPPING_BUILD_REQUIRED", "Failure cannot fall back to an older receipt");
await File.WriteAllTextAsync(source, "GPIO99_0 PIN_2\n");
var failed = await service.BuildAsync(root);
Check(!failed.Success && failed.Log.Contains("Error", StringComparison.OrdinalIgnoreCase), "Raw vendor invalid-function diagnosis retained");
await File.WriteAllTextAsync(source, "GPIO4_4 PIN_2\n", new System.Text.UTF8Encoding(true));
Check((await service.BuildAsync(root)).Success, "UTF-8 BOM accepted without modifying source");
Check((await File.ReadAllBytesAsync(source)).AsSpan(0, 3).SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf }), "Editor source retains BOM");
using (var cancel = new CancellationTokenSource())
{
    try
    {
        await service.BuildAsync(root, new ImmediateProgress(message =>
        {
            if (message.Contains("独立映射镜像", StringComparison.Ordinal))
            {
                cancel.Cancel();
            }
        }), cancel.Token);
        throw new InvalidOperationException("Expected cancellation");
    }
    catch (OperationCanceledException)
    {
        Check(true, "Cancellation before Supra invalidates receipt and removes private staging");
    }
}
Check(!File.Exists(secondImage.Path), "Cancelled build leaves no downloadable image");
Check(!Directory.EnumerateFileSystemEntries(Path.Combine(output, "data", "tool-sessions")).Any(), "Private license staging cleaned after success, failure and cancellation");
Check((await service.BuildAsync(root)).Success, "Fresh build succeeds after cancellation");
await File.WriteAllTextAsync(source, "LED_OUT PIN_2:OUTPUT\n");
Check(!(await service.BuildAsync(root)).Success, "Custom top-level signal cannot silently become an empty mapping");
await File.WriteAllTextAsync(source, "GPIO4_4 BAD_PIN\nGPIO3_3 PIN_21\n");
Check(!(await service.BuildAsync(root)).Success, "Invalid destination cannot be ignored alongside another valid mapping");
await File.WriteAllTextAsync(source, "ASSIGN A B\nGPIO4_4 PIN_2\n");
await Reject(async () => await service.BuildAsync(root), "AG32_MAPPING_CUSTOM_LOGIC", "Custom ASSIGN logic rejected in basic mapping");
await File.WriteAllTextAsync(source, "GPIO4_4 PIN_2\n");
await Reject(async () => await service.BuildAsync(root, new ImmediateProgress(message =>
{
    if (message.Contains("独立映射镜像", StringComparison.Ordinal))
    {
        File.WriteAllText(source, "GPIO4_4 PIN_21\n");
    }
})), "AG32_MAPPING_CHANGED", "VE edited during compilation cannot receive a valid receipt");
Check(!File.Exists(secondImage.Path), "Changed-during-build image is removed");
await JsonStore.WriteAsync(Path.Combine(root, ".studiox/project.json"), project with { Logic = new("AGRV2KL48", "logic/user_logic.v", "logic/pins.ve") });
await Reject(async () => await service.BuildAsync(root), "AG32_MAPPING_CUSTOM_LOGIC", "Basic backend never replaces custom Verilog");
Check(!File.Exists(secondImage.Path), "Custom logic rejection invalidates basic image");
await JsonStore.WriteAsync(Path.Combine(output, "results.json"), new { hardwareConnected = false, realVendorCompile = true, checks = checks.ToArray(), firstImage.Sha256, pin2Sha256 = secondImage.Sha256 });
File.Delete(Path.Combine(service.LicenseDirectory, "license.txt"));
Directory.Delete(service.LicenseDirectory);
Console.WriteLine($"All {checks.Count} checks passed.");

sealed class ImmediateProgress(Action<string> action) : IProgress<string>
{
    public void Report(string value) => action(value);
}
