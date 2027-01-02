using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;
using static StudioX.Engine.Hdl.Ag32TimingOptimization;

internal static class TimingModeProjectChecks
{
    internal static async Task RunAsync(string toolsets, string directory, string archive)
    {
        var output = Path.GetFullPath(directory);
        await ConstrainedProjectChecks.CreateAsync(output, archive, toolsets);
        var root = Path.Combine(output, "pwm_ip");
        var catalog = new ToolsetCatalog(Path.GetFullPath(toolsets));
        var native = new Ag32NativeBuildService(catalog);
        var builder = new BuildService(catalog, userDataDirectory: Path.Combine(output, "data"));
        var manifest = await ProjectService.ReadAsync(root);
        var file = Path.Combine(root, Ag32NativeBuildSettings.RelativePath);
        var initial = await native.ReadSettingsAsync(root);
        if (File.Exists(file) || initial.TimingOptimization != Balanced)

        {
            throw new InvalidDataException("Missing AG32 settings must default to balanced.");
        }

        // 旧格式只写原有字段，避免测试依赖新版本序列化器对默认枚举值的处理。
        await JsonStore.WriteAsync(file, new
        {
            initial.FormatVersion,
            initial.Sources,
            initial.IncludeDirectories,
            initial.Defines,
            initial.SdcFiles
        });
        var settings = await native.ReadSettingsAsync(root);
        if (settings.TimingOptimization != Balanced || settings.SdcFiles.Length != 0 ||
            !Ag32SoftIpDesign.Read(await File.ReadAllBytesAsync(Path.Combine(root, "logic/pins.ve")))
                .Any(ip => ip.Kind == Ag32SoftIpKind.Pwm && ip.NeedsRegisteredPaths))

        {
            throw new InvalidDataException("Expected a legacy PWM project with protected registers in balanced mode.");
        }

        static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var sources = settings.Sources.Concat(["logic/pins.ve", "src/main.c", Ag32SystemSupport.HeaderPath])
            .ToDictionary(name => name, name => Hash(Path.Combine(root, name)));
        byte[]? constraints = null;
        int previousAttempts = 0;
        foreach (var (mode, label) in new[] { (Fast, "快速"), (Balanced, "均衡"), (HighPerformance, "高性能") })
        {
            await native.SaveSettingsAsync(root, settings with
            {
                TimingOptimization = mode
            });
            var reopened = new Ag32NativeBuildService(catalog);
            if ((await reopened.ReadSettingsAsync(root)).TimingOptimization != mode)

            {
                throw new InvalidDataException("Timing mode did not survive reopening: " + mode);
            }
            if (previousAttempts > 0)
            {
                try
                {
                    await reopened.RequireImageAsync(root);
                    throw new InvalidDataException("Switching timing mode retained the old download receipt.");
                }
                catch (StudioXException ex) when (ex.Code == "AG32_LOGIC_STALE")
                {
                }
            }
            var saved = Hash(file);
            var result = await builder.BuildAsync(root);
            var log = Path.Combine(output, mode + ".log");
            await File.WriteAllTextAsync(log, result.Log);
            if (!result.Success || !result.Log.Contains("时序优化 · " + label, StringComparison.Ordinal))

            {
                throw new InvalidDataException($"Missing or failed {mode} joint build. See {log}");
            }
            if (saved != Hash(file) || sources.Any(pair => Hash(Path.Combine(root, pair.Key)) != pair.Value))

            {
                throw new InvalidDataException("Build modified project inputs: " + mode);
            }
            await builder.RequireCurrentArtifactsAsync(root, manifest, result);
            var image = await reopened.RequireImageAsync(root);
            var run = Path.GetDirectoryName(image.Path)!;
            var receipt = await JsonStore.ReadAsync<Ag32NativeBuildReceipt>(Path.Combine(root, Ag32NativeBuildReceipt.RelativePath));
            if (receipt.Settings.TimingOptimization != mode || image.Sha256 != Hash(image.Path) ||
                Directory.GetFiles(run, "pins.bin", SearchOption.AllDirectories).Length != 1)

            {
                throw new InvalidDataException("Timing mode and selected bitstream do not match: " + mode);
            }

            var sdc = await File.ReadAllBytesAsync(Path.Combine(run, "studiox-clocks.sdc"));
            constraints ??= sdc;
            if (sdc.Length == 0 || !constraints.SequenceEqual(sdc))

            {
                throw new InvalidDataException("Changing timing mode altered the SDC: " + mode);
            }
            var route = await File.ReadAllTextAsync(Path.Combine(run, "supra.log"));
            var timing = await Ag32NativeTiming.ReadAsync(run, route, true, default);
            timing.RequirePassing(run, requireCoverage: true);
            var fmax = CheckClock(route);
            // 布局器不同次运行可能存在波动。只比较本次构建中实际被替换的原布局。
            var original = Path.Combine(run, "original-route");
            if (Directory.Exists(original))
            {
                var baseline = await Ag32NativeTiming.ReadAsync(original,
                    await File.ReadAllTextAsync(Path.Combine(original, "supra.log")), true, default);
                timing.RequireSameClockPaths(baseline);
                var originalSdc = await File.ReadAllBytesAsync(Path.Combine(original, "studiox-clocks.sdc"));
                if (!sdc.SequenceEqual(originalSdc) ||
                    baseline.Margin == null || timing.Setup < baseline.Setup || timing.Margin < baseline.Margin ||
                    timing.Setup == baseline.Setup && timing.Margin == baseline.Margin)

                {
                    throw new InvalidDataException("Candidate changed constraints or did not improve timing: " + mode);
                }
            }

            // 以工具实际执行的布局命令计数，包括被放弃的候选，避免按目录名或进度消息推断次数。
            var attempts = Directory.EnumerateFiles(run, "supra.log", SearchOption.AllDirectories)
                .Sum(path => Regex.Count(File.ReadAllText(path), @"(?m)^> place_and_route_design\b"));
            Console.WriteLine($"{mode} · {attempts} layouts · SYSCLK 200 MHz · Fmax {fmax} MHz · " +
                $"{timing.Summary} · image {image.Sha256}");
            if (mode == Fast ? attempts != 1 : attempts <= previousAttempts || mode == HighPerformance && attempts < 6)

            {
                throw new InvalidDataException($"Unexpected number of PWM layouts for {mode}: {attempts}. See {log}");
            }
            previousAttempts = attempts;
        }
        Console.WriteLine("PASS AG32 PWM timing modes, legacy defaults and download receipt invalidation");
    }

    private static decimal CheckClock(string log)
    {
        var start = log.LastIndexOf("*** Post Routing Timing Report ***", StringComparison.Ordinal);
        var end = start < 0 ? -1 : log.IndexOf("Coverage report", start, StringComparison.Ordinal);
        if (end <= start)
        {
            throw new InvalidDataException("Missing post-route clock report.");
        }
        var table = log[start..end];
        var clock = Regex.Match(table,
            @"User constraint:\s*200(?:\.0+)?MHz,\s*Fmax:\s*([\d.]+)MHz,\s*Clock:\s*pll_inst\|clkout0\b");
        if (!clock.Success || !decimal.TryParse(clock.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var fmax) || fmax < 200)

        {
            throw new InvalidDataException("Expected a passing 200 MHz SYSCLK.");
        }
        foreach (var kind in new[] { "setup", "hold" })

        {
            if (!Regex.IsMatch(table, $@"(?m)^\s*Worst\s+{kind}:\s*-?[\d.]+,\s*with clock pll_inst\|clkout0\s*$"))

            {
                throw new InvalidDataException("Missing SYSCLK " + kind + " paths.");
            }
        }
        return fmax;
    }
}
