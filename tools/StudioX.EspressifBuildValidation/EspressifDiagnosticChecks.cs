using StudioX.Engine;
using StudioX.Foundation;
using System.Security.Cryptography;

internal static class EspressifDiagnosticChecks
{
    internal static async Task CheckPublicationAsync(string output)
    {
        var folder = Path.Combine(output, "idf-inputs-" + Guid.NewGuid().ToString("N"));
        await EspressifReuseChecks.RunAsync(Path.Combine(folder, "reuse"));
        await CheckMirrorAsync(Path.Combine(folder, "mirror"));
        var root = Path.Combine(folder, "root");
        var stage = Path.Combine(folder, "stage");
        var config = Path.Combine(root, "sdkconfig");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(stage);
        await File.WriteAllTextAsync(config, "original");
        await File.WriteAllTextAsync(Path.Combine(stage, "sdkconfig"), "generated");
        var initial = new Dictionary<string, string> { ["sdkconfig"] = Convert.ToHexString(SHA256.HashData("original"u8)) };
        const string old = "managed_components/old/file.c";
        initial.Add(old, "missing");
        await ExpectRejectionAsync(old);
        initial.Remove(old);
        Directory.CreateDirectory(Path.Combine(stage, ".studiox"));
        Directory.CreateDirectory(Path.Combine(stage, ".build"));
        var description = PathBoundary.Resolve(stage, ".build/project_description.json");
        await File.WriteAllTextAsync(PathBoundary.Resolve(stage, ".studiox/selected"), "private");
        await JsonStore.WriteAsync(description, new
        {
            project_path = stage,
            config_file = ".studiox/selected"
        });
        await ExpectRejectionAsync(".studiox/selected");
        File.Delete(description);
        const string selected = "config/user-sdkconfig";
        const string original = "CONFIG_LOG_DEFAULT_LEVEL=3\n";
        const string generated = "# CONFIG_LOG_DEFAULT_LEVEL_INFO is not set\nCONFIG_LOG_DEFAULT_LEVEL=4\n";
        foreach (var path in new[] { "main.c", "sdkconfig.defaults", "sdkconfig.rename" })
        {
            var other = PathBoundary.Resolve(stage, path);
            await File.WriteAllTextAsync(other, generated);
            await JsonStore.WriteAsync(description, new
            {
                project_path = stage,
                config_file = path
            });
            await ExpectRejectionAsync(path);
            File.Delete(other);
        }
        Directory.CreateDirectory(Path.Combine(stage, "config"));
        var native = PathBoundary.Resolve(stage, selected);
        var user = PathBoundary.Resolve(root, selected);
        await File.WriteAllTextAsync(native, original);
        await JsonStore.WriteAsync(description, new
        {
            project_path = root,
            config_file = native
        });
        await ExpectRejectionAsync(selected);
        await JsonStore.WriteAsync(description, new
        {
            project_path = stage,
            config_file = config
        });
        await ExpectRejectionAsync(selected);
        await JsonStore.WriteAsync(description, new
        {
            project_path = stage,
            config_file = selected
        });
        Directory.CreateDirectory(Path.GetDirectoryName(user)!);
        const string businessInput = "CONFIG_VALUE + 1 == 7;\n";
        await File.WriteAllTextAsync(user, businessInput);
        initial[selected] = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(user)));
        await ExpectRejectionAsync(selected);
        if (await File.ReadAllTextAsync(user) != businessInput)
        {
            throw new InvalidOperationException("Overwritten non-config input");
        }
        initial.Remove(selected);
        File.Delete(user);
        await EspressifProjectWorkspace.PublishGeneratedInputsAsync(root, stage, initial, default);
        if (await File.ReadAllTextAsync(user) != original)
        {
            throw new InvalidOperationException("Missing custom SDKCONFIG");
        }
        initial[selected] = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(user)));
        await File.WriteAllTextAsync(config, "original");
        await File.WriteAllTextAsync(native, generated);
        await File.WriteAllTextAsync(native + ".old", generated);
        await ExpectRejectionAsync(selected + ".old");
        File.Copy(user, native + ".old", overwrite: true);
        await File.WriteAllTextAsync(user, "CONFIG_USER_EDIT=y\n");
        await ExpectRejectionAsync(selected);
        if (await File.ReadAllTextAsync(user) != "CONFIG_USER_EDIT=y\n")
        {
            throw new InvalidOperationException("Lost concurrent edit");
        }
        await File.WriteAllTextAsync(user, original);
        const string unselected = "config/sdkconfig.other";
        await File.WriteAllTextAsync(PathBoundary.Resolve(stage, unselected), generated);
        await ExpectRejectionAsync(unselected);
        File.Delete(PathBoundary.Resolve(stage, unselected));
        await JsonStore.WriteAsync(description, new
        {
            project_path = stage,
            config_file = native
        });
        await File.WriteAllTextAsync(native, "int main(void) { return 0; }");
        await ExpectRejectionAsync(selected);
        await File.WriteAllTextAsync(native, generated);
        await EspressifProjectWorkspace.PublishGeneratedInputsAsync(root, stage, initial, default);
        if (await File.ReadAllTextAsync(config) != "generated")
        {
            throw new InvalidOperationException("Missing configuration");
        }
        if (await File.ReadAllTextAsync(user) != generated || await File.ReadAllTextAsync(user + ".old") != original)

        {
            throw new InvalidOperationException("Custom SDKCONFIG or original backup not published");
        }
        Console.WriteLine("PASS custom SDKCONFIG creation, update, exact backup, path scope and concurrent edits");
        Console.WriteLine("PASS generated SDK config, removed dependency and protected project metadata");

        async Task ExpectRejectionAsync(string path)
        {
            try
            {
                await EspressifProjectWorkspace.PublishGeneratedInputsAsync(root, stage, initial, default);
            }
            catch (StudioXException error) when (error.Code == "ESPRESSIF_BUILD_CHANGED" && error.Message.Contains(path, StringComparison.Ordinal))
            {
                if (await File.ReadAllTextAsync(config) == "original")
                {
                    return;
                }
            }
            throw new InvalidOperationException("Unexpected publication when SDK changed " + path);
        }
    }

    private static async Task CheckMirrorAsync(string fixture)
    {
        var root = Directory.CreateDirectory(Path.Combine(fixture, "工程 副本")).FullName;
        var stage = Directory.CreateDirectory(Path.Combine(fixture, "stage")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "src", "empty"));
        Directory.CreateDirectory(Path.Combine(stage, "sdkconfig"));
        await File.WriteAllTextAsync(Path.Combine(stage, "sdkconfig", "stale"), "stale");
        await File.WriteAllTextAsync(Path.Combine(stage, "src"), "stale file");
        var build = Directory.CreateDirectory(Path.Combine(stage, ".build")).FullName;
        await File.WriteAllTextAsync(Path.Combine(build, "keep"), "cached");
        var config = Path.Combine(root, "sdkconfig");
        await File.WriteAllTextAsync(config, "old");
        var initial = new Dictionary<string, string>();
        for (var i = 0; i < 64; i++)
        {
            var path = $"src/{i}.c";
            var bytes = System.Text.Encoding.UTF8.GetBytes($"int symbol_{i};\n");
            await File.WriteAllBytesAsync(PathBoundary.Resolve(root, path), bytes);
            initial.Add(path, Convert.ToHexString(SHA256.HashData(bytes)));
        }
        initial.Add("sdkconfig", Convert.ToHexString(SHA256.HashData("old"u8)));
        await EspressifProjectWorkspace.SynchronizeInputsAsync(root, stage, default);
        var file = PathBoundary.Resolve(stage, "src/63.c");
        var stamp = File.GetLastWriteTimeUtc(file);
        await File.WriteAllTextAsync(file, "int symbol_99;\n");
        File.SetLastWriteTimeUtc(file, stamp);
        await File.WriteAllTextAsync(Path.Combine(stage, "sdkconfig"), "new");
        try
        {
            await EspressifProjectWorkspace.PublishGeneratedInputsAsync(root, stage, initial, default);
            throw new InvalidOperationException("Changed source accepted during concurrent hash checks");
        }
        catch (StudioXException error) when (error.Code == "ESPRESSIF_BUILD_CHANGED" && error.Message.Contains("src/63.c", StringComparison.Ordinal))
        {
            if (await File.ReadAllTextAsync(config) != "old")
            {
                throw new InvalidOperationException("Premature SDKCONFIG publication");
            }
        }
        await EspressifProjectWorkspace.SynchronizeInputsAsync(root, stage, default);
        if (await File.ReadAllTextAsync(file) != "int symbol_63;\n" ||
            !Directory.Exists(Path.Combine(stage, "src", "empty")) || await File.ReadAllTextAsync(Path.Combine(build, "keep")) != "cached" ||
            Directory.GetFiles(Path.Combine(stage, "src")).Length != 64)

        {
            throw new InvalidOperationException("Incorrect parallel mirror repair or leftover temporary files");
        }
        Console.WriteLine("PASS ESP-IDF file and directory changes, same-size repair, empty include dir and publication barrier");
    }

    internal static void Run()
    {
        const string failure = """
            FAILED: esp-idf/esp_lcd/CMakeFiles/__idf_esp_lcd.dir/rgb/esp_lcd_panel_rgb.c.obj
            during RTL pass: ira
            esp_lcd_panel_rgb.c:700:1: internal compiler error: Segmentation fault
            ninja: build stopped: subcommand failed.
            """;
        var ice = new ProcessResult(2, failure, "ninja failed with exit code 1", false, false);
        var rejected = new[]
        {
            ice with { ExitCode = 0 },
            ice with { TimedOut = true },
            ice with { OutputTruncated = true },
            ice with { StandardOutput = failure.Replace(".obj", ".elf") },
            ice with { StandardOutput = failure.Replace("internal compiler error: Segmentation fault", "error: undeclared") },
            ice with { StandardOutput = failure.Replace("ninja: build stopped", "stopped") },
            ice with { StandardOutput = failure + "\nFAILED: another.obj" },
            ice with { StandardError = "main.c:4:2: error: #error deliberate" },
            ice with { StandardError = "main.c:4:2: fatal error: header missing" }
        };
        if (!EspressifBuildBackend.IsCompilerCrash(ice) || rejected.Any(EspressifBuildBackend.IsCompilerCrash))

        {
            throw new InvalidOperationException("Incorrect Xtensa GCC crash classification.");
        }
        Console.WriteLine("PASS Xtensa GCC internal crash; " + rejected.Length + " unrelated failures and exclusions");
    }
}
