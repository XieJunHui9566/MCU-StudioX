using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using StudioX.Engine;
using StudioX.Engine.Arduino;
using StudioX.Extensions;
using StudioX.Foundation;
using StudioX.Packages;
using static FrameworkChecks;

internal static class StorageChecks
{
    private static readonly Func<string, CancellationToken, Task<string>> DebugStamp =
        typeof(ProjectService).Assembly.GetType("StudioX.Engine.Debugging.DebugSourceStamp", true)!
            .GetMethod("ComputeAsync", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<string, CancellationToken, Task<string>>>();

    internal static async Task RunAsync(string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("需要全新的隔离目录。");
        }
        var source = Directory.CreateDirectory(Path.Combine(output, "project")).FullName;
        var device = Directory.CreateDirectory(Path.Combine(source, "device")).FullName;
        var files = Directory.CreateDirectory(Path.Combine(source, "src", "中文")).FullName;
        for (var i = 0; i < 720; i++)
        {
            File.WriteAllText(Path.Combine(files, $"item{i:D4}.c"), $"int value{i} = {i};\n");
        }
        await File.WriteAllTextAsync(Path.Combine(device, "main.c"), "int main(void) { return 0; }\n");
        await File.WriteAllTextAsync(Path.Combine(device, "memory.ld"), "SECTIONS {}\n");
        var chip = new DeviceDefinition("fixture", "Fixture", "arm", 0x08000000, 1024, 0x20000000, 1024,
            "fixture.tools", "1.0.0", "fixture-compiler", [], [], [], ["main.c"], "memory.ld", [], [],
            [new ProjectTemplate("minimal", "Minimal", "Offline fixture", "main.c")]);
        await JsonStore.WriteAsync(Path.Combine(device, "manifest.json"),
            new PackManifest(1, "fixture.pack", "1.0.0", "Fixture", "Offline", [chip]));
        var project = new ProjectManifest(1, "test", "fixture.pack", "1.0.0", new string('0', 64),
            chip.Id, "minimal", chip.ToolsetId, chip.ToolsetVersion, chip.CompilerId);
        await JsonStore.WriteAsync(Path.Combine(source, ".studiox", "project.json"), project);

        var results = new List<Sample>();
        var all = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
        var expected = Reference(source, all.Order(StringComparer.Ordinal));
        var debug = Reference(source, all.Where(p => Path.GetExtension(p) is ".c" or ".ld").Order(StringComparer.OrdinalIgnoreCase));
        await MeasureAsync(results, "source-724", async () =>
        {
            Require(await ArduinoSourceSnapshot.HashAsync(source, true, default) == expected);
        });
        await MeasureAsync(results, "debug-722", async () =>
        {
            Require(await DebugStamp(source, default) == debug);
        });
        await MeasureAsync(results, "component-metadata-200", async () =>
        {
            for (var i = 0; i < 200; i++)
            {
                Require((await ProjectDevelopmentComponents.ReadAsync(source, project)).Single().Id == chip.ToolsetId);
            }
        });
        await ArchivesAsync(output, device, files, results);
        await JsonStore.WriteAsync(Path.Combine(output, "measurements.json"), results);
    }

    internal static string Reference(string root, IEnumerable<string> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files)
        {
            var path = Path.GetRelativePath(root, file).Replace('\\', '/');
            hash.AppendData(Encoding.UTF8.GetBytes(path + "\0"));
            hash.AppendData(SHA256.HashData(File.ReadAllBytes(file)));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task ArchivesAsync(string output, string device, string files, List<Sample> results)
    {
        var payload = Directory.CreateDirectory(Path.Combine(device, "include")).FullName;
        var pluginSource = Directory.CreateDirectory(Path.Combine(output, "plugin-source")).FullName;
        var index = new Dictionary<string, string>();
        for (var i = 0; i < 360; i++)
        {
            var name = $"item{i:D4}.c";
            var file = Path.Combine(files, name);
            var entry = i == 0 ? "fixture.dll" : name;
            File.Copy(file, Path.Combine(payload, name));
            File.Copy(file, Path.Combine(pluginSource, entry));
            index[entry] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        }
        await JsonStore.WriteAsync(Path.Combine(pluginSource, "plugin.json"),
            new PluginManifest(1, 1, "fixture.decoder", "1.0.0", "Fixture", "fixture.dll", "Fixture", ["decode"], index));
        var plugin = Path.Combine(output, "fixture.studioxplugin");
        ZipFile.CreateFromDirectory(pluginSource, plugin);
        var run = 0;
        string archive = "";
        await MeasureAsync(results, "pack-write-363", async () =>
        {
            archive = Path.Combine(output, $"pack-{run++}.mcupack");
            await PackArchiveWriter.WriteAsync(device, archive);
        });
        InstalledPack? installed = null;
        await MeasureAsync(results, "pack-import-363", async () =>
        {
            var repository = new PackRepository(Path.Combine(output, $"packs-{run++}"));
            var next = await repository.ImportAsync(archive);
            Require(installed is null || installed.ContentHash == next.ContentHash);
            installed = next;
        });
        Require((await PackRepository.VerifyAsync(installed!)).ContentHash == installed!.ContentHash);
        await MeasureAsync(results, "plugin-import-360", async () =>
        {
            var repository = new PluginRepository(Path.Combine(output, $"plugins-{run++}"));
            Require((await repository.ImportAsync(plugin)).Manifest.Sha256.Count == index.Count);
        });
    }

    private static void Require(bool value)
    {
        if (!value)
        {
            throw new InvalidOperationException("文件内容、顺序或快照校验结果发生变化。");
        }
    }
}
