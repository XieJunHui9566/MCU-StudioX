using StudioX.Application;
using StudioX.Application.Editing;
using StudioX.Application.Health;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;
using System.Text.Json;

internal static class IdentityChecks
{
    public static async Task<int> RunAsync(string runtime, string directory)
    {
        var root = Path.GetFullPath(directory);
        if (Directory.Exists(root))
        {
            throw new InvalidOperationException("Use a new validation directory.");
        }
        var project = Path.Combine(root, "board");
        string At(string file) => Path.Combine(project, file);
        Directory.CreateDirectory(At("cmake/stm32cubemx"));
        Directory.CreateDirectory(At("Core/Src"));
        foreach (var file in new[] { "CMakeLists.txt", "cmake/stm32cubemx/CMakeLists.txt", "cmake/gcc-arm-none-eabi.cmake" })
        {
            await File.WriteAllTextAsync(At(file), "# fixture\n");
        }
        await using var services = new WorkbenchService(runtime, Path.Combine(root, "user-data"));
        var ioc = At("board.ioc");
        const string f1 = "Mcu.CPN= \nmcu.username = STM32F103C8Tx \nMcu.Name=STM32F103C(8-B)Tx\nProjectManager.KeepUserCode=false\n";
        const string f4 = "Mcu.CPN=STM32F407ZGT6\nMcu.Name=STM32F407Z(E-G)Tx\nProjectManager.DeviceId=STM32F407ZGTx\nProjectManager.KeepUserCode=true\n";
        await File.WriteAllTextAsync(ioc, f1);
        var inspection = await services.CubeMx.InspectAsync(project);
        Check(inspection is { TargetId: "STM32F103C8", FlashKiB: 64, KeepUserCode: false }, "Legacy CubeMX name");
        var first = await services.CubeMx.ImportAsync(project, buildType: "Release");
        // 只检查启动计划，不运行厂商程序。预设路径含中文和空格，不得回退到工程内的可执行文件。
        var editorFolder = Directory.CreateDirectory(Path.Combine(root, "图形 工具")).FullName;
        var editor = Path.Combine(editorFolder, CubeMxLauncher.ExecutableName);
        await File.WriteAllBytesAsync(editor, []);
        var start = await CubeMxLauncher.PrepareAsync(project, first, editor, default);
        Check((await ProjectConfigurationLauncher.For(first)!.CheckConfigurationAsync(project, first, default))
            .Warning?.Contains("Keep User Code") == true, "Missing disabled user code protection warning");
        Check(start.FileName == editor && start.WorkingDirectory == editorFolder && !start.UseShellExecute &&
            start.ArgumentList.SequenceEqual([ioc]) && start.Arguments.Length == 0, "CubeMX receives only the absolute IOC path");
        await Reject("CUBEMX_PROJECT", () => CubeMxLauncher.PrepareAsync(project, first with { Kind = ProjectKind.Pack }, editor, default));
        await Reject("CUBEMX_LAUNCHER", () => CubeMxLauncher.PrepareAsync(project, first, CubeMxLauncher.ExecutableName, default));
        await Reject("CUBEMX_LAUNCHER", () => CubeMxLauncher.PrepareAsync(project, first, ioc, default));
        await File.WriteAllTextAsync(At("extra.ioc"), f1);
        await Reject("CUBEMX_IOC", () => CubeMxLauncher.PrepareAsync(project, first, editor, default));
        File.Delete(At("extra.ioc"));
        var probe = new DownloadOptions("cmsis-dap", 1000);
        await services.Downloads.SaveOptionsAsync(project, probe);
        var manifestFile = At(".studiox/project.json");
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(manifestFile))!;
        manifest["extension"] = "preserve";
        manifest["cubeMx"]!["additionalSetting"] = 123;
        var original = manifest.ToJsonString();
        await File.WriteAllTextAsync(manifestFile, original);
        var main = At(CubeMxSourceProtection.MainPath);
        const string outside = "/* USER CODE END WHILE */\r\n    blink();\r\n    /* USER CODE BEGIN 3 */\r\n  }\r\n  /* USER CODE END 3 */";
        const string inside = "/* USER CODE END WHILE */\n\n    /* USER CODE BEGIN 3 */\n    blink();\n  }\n  /* USER CODE END 3 */";
        await File.WriteAllTextAsync(main, outside);
        var health = await services.ProjectHealth.InspectAsync(project);
        Check(health.Checks.Any(row => row is { Code: "HEALTH_CUBEMX_KEEP", State: HealthState.Warning }) &&
            health.Checks.Any(row => row is { Code: "HEALTH_CUBEMX_LOOP", State: HealthState.Warning }), "Missing overwrite warning");
        var before = await services.Files.ReadAsync(project, CubeMxSourceProtection.MainPath);
        var launch = await ConfigurationSourceProtection.CaptureForLaunchAsync(services.Files, services.LocalHistory,
            project, first, [], default);
        Check(launch.Warning is not null && launch.SourceRisk is { FirstLine: 2, LastLine: 2, Count: 1, MissingMarker: false } located &&
              located.RelativePath == before.RelativePath && located.DiskHash == before.DiskHash,
            "CubeMX configuration warning lost the saved source location");
        var invalid = At("unreadable.c");
        await File.WriteAllBytesAsync(invalid, [0, 0xff, 0]);
        var partial = await ConfigurationSourceProtection.CaptureForLaunchAsync(services.Files, services.LocalHistory,
            project, first, ["unreadable.c"], default);
        Check(launch.HistoryError == null && partial.HistoryError is StudioXException &&
              partial.SourceRisk == launch.SourceRisk && partial.Warning == launch.Warning,
            "An unreadable sibling must not suppress the source or Keep User Code warning");
        File.Delete(invalid);
        var repeated = inside + "\r\n" + outside.Replace("blink();", "blink();\r\n    toggle();\r\n\r\n    transmit();") + "\n" + outside;
        Check(CubeMxSourceProtection.FindRisk(before with { Text = repeated }) is { FirstLine: 8, LastLine: 9, Count: 3 },
            "Empty regions, repeated markers and multiple code blocks must locate the first non-empty block");
        Check(CubeMxSourceProtection.FindRisk(before with
        {
            Text = "\n/* USER CODE END WHILE */\n}\n\nint other(void);"
        })
            is { FirstLine: 2, LastLine: 2, Count: 1, MissingMarker: true }, "Unpaired marker must not select remaining functions");
        Check(CubeMxSourceProtection.FindRisk(before with { RelativePath = "Drivers/test/main.c" }) is null,
            "No navigation to unrelated source files");
        Check(await CubeMxSourceProtection.CaptureAsync(services.LocalHistory, project, before, "before", default) is not null, "Missing loop protection");
        await File.WriteAllTextAsync(main, inside);
        Check(CubeMxSourceProtection.Warning(await services.Files.ReadAsync(project, before.RelativePath)) is null, "Safe placement flagged");
        await Reject("EDITOR_FILE_CHANGED", () => services.Files.SaveAsync(project, before, "unsaved draft"));
        Check((await services.LocalHistory.ListAsync(project, before.RelativePath)).Single().Text == outside &&
            await File.ReadAllTextAsync(main) == inside, "External regeneration lost saved history or disk change");
        foreach (var conflicting in new[] { f4 + "Mcu.CPN=STM32F103C8T6", f4 + "Mcu.UserName=STM32F407ZETx",
            "Mcu.CPN=STM32F103C8T6\nMcu.Name=STM32F103C(C-D)Tx",
            "Mcu.CPN=STM32G431CBT6\nMcu.UserName=STM32G431CBUx",
            "Mcu.CPN=STM32G431CBT6\nMcu.Name=STM32G474R(B-C-E)Tx",
            "Mcu.CPN=STM32G431CBT6\nMcu.UserName=STM32G431CBTxZ",
            "Mcu.CPN=STM32H743ZIT6\nProjectManager.DeviceId=STM32H743ZGTx" })
        {
            await File.WriteAllTextAsync(ioc, conflicting);
            await Reject("CUBEMX_IDENTITY", () => services.CubeMx.InspectAsync(project));
            Check(await services.Downloads.ConfigurationAsync(project) is null, "Conflicting identity offered a probe");
        }
        await Reject("CUBEMX_IDENTITY", () => CubeMxLauncher.PrepareAsync(project, first, editor, default));
        File.Delete(ioc);
        await Reject("CUBEMX_IOC", () => CubeMxLauncher.PrepareAsync(project, first, editor, default));
        ioc = At("changed.ioc");
        await File.WriteAllTextAsync(ioc, f1);
        await Reject("CUBEMX_CHANGED", () => CubeMxLauncher.PrepareAsync(project, first, editor, default));
        await File.WriteAllTextAsync(ioc, f4);
        await Reject("CUBEMX_CHANGED", () => CubeMxLauncher.PrepareAsync(project, first, editor, default));
        var confirmed = await services.CubeMx.InspectAsync(project);
        Check(await services.Downloads.ConfigurationAsync(project) is null && confirmed.FlashKiB == 1024, "Changed part");
        await File.WriteAllTextAsync(ioc, f1);
        await Reject("CUBEMX_CHANGED", () => services.CubeMx.ApplyInspectionAsync(confirmed, first, null, "Release"));
        Check(await File.ReadAllTextAsync(At(".studiox/project.json")) == original, "Stale preview replaced configuration");
        await File.WriteAllTextAsync(ioc, f4);
        await Reject("CUBEMX_REFRESH", () => services.CubeMx.ApplyInspectionAsync(confirmed, first with { Kind = ProjectKind.Pack }, null, "Debug"));
        var second = await services.CubeMx.ApplyInspectionAsync(confirmed, first, null, "Release");
        var saved = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(manifestFile))!;
        Check((string?)saved["extension"] == "preserve" && (int?)saved["cubeMx"]?["additionalSetting"] == 123, "Extension fields overwritten");
        Check(second is { DeviceId: "STM32F407ZGT6", CubeMx: { IocFile: "changed.ioc", BuildType: "Release" } } &&
            (await services.Downloads.ConfigurationAsync(project))?.Options == probe, "Refresh did not preserve settings");
        await Reject("CUBEMX_CHANGED", () => services.CubeMx.ApplyInspectionAsync(confirmed, first, null, "Release"));
        await File.WriteAllTextAsync(ioc, "Mcu.CPN=STM32G431CBT6TR\nMcu.Name=STM32G431C(6-8-B)Tx\nProjectManager.DeviceId=STM32G431CBTx");
        var g4 = await services.CubeMx.InspectAsync(project);
        Check(g4 is { TargetId: "STM32G431CB", Core: "Cortex-M4", FlashKiB: 128 }, "G4 ordering suffix");
        second = await services.CubeMx.ApplyInspectionAsync(g4, second, null, "Debug");
        Check((await services.Downloads.ConfigurationAsync(project))?.Options == probe, "G4 refresh lost probe");
        foreach (var part in new[] { "STM32F103C(8-B)Tx", "STM32H563ZIT6", "STM32H745ZIT6", "STM32F407ZxTx",
            "STM32G431C(6-8-B)Tx", "STM32G431CBT6Z", "STM32G431CB", "STM32G431CBQ6", "STM32G431CBT6-unknown", "STM32N645A0H6Q" })
        {
            await File.WriteAllTextAsync(ioc, $"Mcu.Name={part}\n");
            var next = await services.CubeMx.InspectAsync(project);
            second = await services.CubeMx.ApplyInspectionAsync(next, second, null, "Debug");
            Check(next.TargetId is null && ProjectCapabilities.For(second) is { Build: true, Download: false, Debug: false } &&
                await services.Downloads.ConfigurationAsync(project) is null, "Unsupported capacity or series offered a probe");
        }
        var counts = await CheckCatalog(ioc, project, services, second);
        var result = $"PASS: {counts}. Legacy and explicit parts, shared groups, conflicts, changed identity, guarded refresh, retained probe, USER CODE and local history. No hardware.";
        await File.WriteAllTextAsync(Path.Combine(root, "result.txt"), result);
        Console.WriteLine(result);
        return 0;
    }

    private static async Task<string> CheckCatalog(string ioc, string project, WorkbenchService services, ProjectManifest manifest)
    {
        using var input = typeof(CubeMxIdentity).Assembly.GetManifestResourceStream("StudioX.Engine.Resources.stm32-cubemx.json")!;
        using var catalog = await JsonDocument.ParseAsync(input);
        int count = 0, enabled = 0;
        var series = new HashSet<string>();
        foreach (var row in catalog.RootElement.GetProperty("devices").EnumerateArray())
        {
            var part = row.GetProperty("part").GetString()!;
            var selector = row.GetProperty("selector").GetString()!;
            var orderCode = part.Replace('x', '6');
            await File.WriteAllTextAsync(ioc, $"Mcu.CPN={orderCode}\nMcu.UserName={part}\nProjectManager.DeviceId={part}\nMcu.Name={selector}");
            var inspection = await services.CubeMx.InspectAsync(project);
            var id = row.GetProperty("id").GetString();
            Check(inspection.RecognizedDevice == id && inspection.FlashKiB == row.GetProperty("flashKiB").GetUInt32() &&
                  inspection.Core == row.GetProperty("core").GetString(), "Lost identity: " + part);
            var current = manifest with
            {
                DeviceId = orderCode
            };
            var config = Stm32DownloadCatalog.Find(current);
            var capabilities = ProjectCapabilities.For(current);
            bool supported = !row.TryGetProperty("block", out _);
            Check(capabilities.Download == supported && capabilities.Debug == supported && (config != null) == supported &&
                inspection.TargetId == (supported ? id : null), "Unexpected target availability: " + part);
            if (config is not null)
            {
                Check(OpenOcdDebugPlanner.ResolveTarget(config).Core == inspection.Core &&
                    config.Device.FlashBytes == inspection.FlashKiB * 1024 && config.OpenOcdWorkingDirectory(project) == "" &&
                    config.TargetScriptText!.Contains("target/" + row.GetProperty("script").GetString() + ".cfg", StringComparison.Ordinal),
                    "Inconsistent debug target: " + part);
                enabled++;
                series.Add(row.GetProperty("series").GetString()!);
            }
            count++;
        }
        Check(count == 2106 && enabled == 1793 && series.Count == 15, "Unexpected catalog coverage");
        return $"{count} CubeMX selections, {enabled} enabled across {series.Count} additional series";
    }

    private static async Task Reject(string code, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (StudioXException error) when (error.Code == code)
        {
            return;
        }
        throw new InvalidOperationException("Expected " + code);
    }

    private static void Check(bool condition, string label)
    {
        if (!condition)
        {
            throw new InvalidOperationException(label);
        }
    }
}
