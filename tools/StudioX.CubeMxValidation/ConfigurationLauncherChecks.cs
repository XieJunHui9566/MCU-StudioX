using StudioX.Application;
using StudioX.Application.Editing;
using StudioX.Engine;
using StudioX.Foundation;

internal static class ConfigurationLauncherChecks
{
    // 空文件只用于验证程序路径与启动参数，不执行任何厂商程序。
    public static async Task RunAsync(string root)
    {
        var data = Path.Combine(root, "preferences");
        var tools = Directory.CreateDirectory(Path.Combine(root, "图形 工具")).FullName;
        var history = new LocalHistoryService(data);
        var files = new ProjectFileService(history);
        foreach (var (family, extension, name, executable, part, body) in new[]
        {
            ("at32", ".ATWP", "AT32 Work Bench", "AT32_Work_Bench.exe", "AT32F011C8T7",
                "<Root><MCUInfo><MCUName>AT32F011C8T7</MCUName></MCUInfo></Root>"),
            ("gd32", ".gdc", "GD32 Embedded Builder", "GD32EmbeddedBuilder.exe", "GD32F307VCT6",
                "FileVersion=1\nMCUPartNo=GD32F307VCT6\n"),
            ("py32", ".pysprj", "PY32Studio", "PY32Studio.exe", "PY32F030K28U6TR",
                """{"version":6,"chip":"PY32F030K28U6TR"}""")
        })
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "再次生成 " + family)).FullName;
            var file = "中文 & 设备" + extension;
            var path = Path.Combine(folder, file);
            var program = Path.Combine(tools, executable);
            var project = new ProjectManifest(1, Path.GetFileNameWithoutExtension(file), "", "", "", part, "",
                CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId,
                ProjectKind.Vendor, EntryFile: "src/main.c", Vendor: new(file, name));
            await File.WriteAllTextAsync(path, body);
            await File.WriteAllBytesAsync(program, []);
            await JsonStore.WriteAsync(Path.Combine(data, family + "-launcher.json"), program);
            var editor = ProjectConfigurationLauncher.For(project)!;
            Check(editor.DisplayName == name && editor.ExecutableName == executable &&
                await editor.FindAsync(data, default) == program && ProjectChangePolicy.IsBuildInput(file), "wrong editor");
            Check(ProjectConfigurationLauncher.For(project with { Kind = ProjectKind.Pack }) is null &&
                ProjectConfigurationLauncher.For(project with { Vendor = new(file, "Other") }) is null, "untrusted editor");
            // 导出文件不完整时，应能从配置文件恢复，避免依赖完整编译才能进入生成器。
            var plan = await editor.PrepareAsync(folder, project, program, default);
            Check(!plan.UseShellExecute && plan.WorkingDirectory == tools && plan.FileName == program && plan.Arguments == "" &&
                (family == "gd32" ? plan.ArgumentList.Count == 0 : plan.ArgumentList.SequenceEqual([path])), "incorrect arguments");
            var local = Path.Combine(folder, executable);
            await File.WriteAllBytesAsync(local, []);
            await Reject("VENDOR_LAUNCHER", () => editor.PrepareAsync(folder, project, local, default));
            await Reject("VENDOR_LAUNCHER", () => editor.PrepareAsync(folder, project, path, default));
            await File.WriteAllTextAsync(path, body.Replace(part, part[..^1] + "8"));
            await Reject("VENDOR_CHANGED", () => editor.PrepareAsync(folder, project, program, default));
            await File.WriteAllTextAsync(path, body);
            var extra = Path.Combine(folder, "extra.ioc");
            await File.WriteAllTextAsync(extra, "Mcu.CPN=STM32F103C8T6");
            await Reject("PROJECT_AMBIGUOUS", () => editor.PrepareAsync(folder, project, program, default));
            File.Delete(extra);
            if (family == "at32")
            {
                const string stale = "<ProjectInfomation><ProjectName>old</ProjectName><ProjectLocation>other</ProjectLocation>" +
                    "<KeepUserCode>false</KeepUserCode></ProjectInfomation>";
                await File.WriteAllTextAsync(path, body.Replace("</Root>", stale + "</Root>"));
                var (current, warning) = await editor.CheckConfigurationAsync(folder, project, default);
                Check(current == path && warning?.Contains("生成目录") == true && warning.Contains("保留用户代码"),
                    "Work Bench stale location or user code retention warning");
                await File.WriteAllTextAsync(path, body);
            }

            var source = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "src")).FullName, "main.c");
            var header = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "Inc")).FullName, "user.h");
            await File.WriteAllTextAsync(source, "int user_before_regeneration;");
            await File.WriteAllTextAsync(header, "extern int user_before_regeneration;");
            var snapshot = await ConfigurationSourceProtection.CaptureAsync(files, history, folder, project, [], default);
            Check(snapshot.Count == 3 && snapshot.Warning is null, "incomplete history");
            await File.WriteAllTextAsync(source, "int replaced;");
            Check((await history.ListAsync(folder, project.EntryFile!, default)).Single().Text == "int user_before_regeneration;" &&
                (await history.ListAsync(folder, file, default)).Single().Text == body &&
                (await history.ListAsync(folder, "Inc/user.h", default)).Count == 1 &&
                !Directory.Exists(Path.Combine(folder, ".studiox")), "source history or project mutation");
            Console.WriteLine($"PASS {name} launch plan, partial regeneration, project guards, per-tool preference and source history.");
        }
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

    private static void Check(bool success, string label)
    {
        if (!success)
        {
            throw new InvalidOperationException(label);
        }
    }
}
