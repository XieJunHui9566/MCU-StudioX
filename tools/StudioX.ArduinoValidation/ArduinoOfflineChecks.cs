using System.Runtime.InteropServices;
using System.Security.AccessControl;
using StudioX.Engine;
using StudioX.Engine.Arduino;
using StudioX.Foundation;

internal static class ArduinoOfflineChecks
{
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CreateHardLink(string link, string existing, nint security);

    internal static async Task RunAsync(string evidence, string runtime)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }
        if (Directory.Exists(evidence))
        {
            throw new IOException("Choose a new, empty evidence path.");
        }
        var data = Path.Combine(evidence, "data");
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"));
        var arduino = new ArduinoBuildService(catalog, data);
        var root = Path.Combine(evidence, "中文 example", "OfflineBlink");
        var project = await new ArduinoProjectService().CreateAsync("OfflineBlink", "uno", root);
        var settings = new ArduinoProjectSettings("uno", [new("OfflineProbe", "1.2.3")]);
        await JsonStore.WriteAsync(Path.Combine(root, ".studiox", "project.json"), project with
        {
            Arduino = settings
        });
        var library = Path.Combine(new ArduinoRuntime(catalog, data).LibraryRoot(settings), "libraries", "OfflineProbe");
        Directory.CreateDirectory(Path.Combine(library, "src"));
        var metadata = Path.Combine(library, "library.properties");
        await File.WriteAllTextAsync(metadata, """
            name=OfflineProbe
            version=1.2.3
            author=StudioX
            maintainer=StudioX
            sentence=Offline test
            paragraph=Offline test
            category=Other
            url=https://example.com
            architectures=*
            """);
        await File.WriteAllTextAsync(Path.Combine(library, "src", "OfflineProbe.h"), "#define PROBE_LED LED_BUILTIN\n");
        await File.WriteAllTextAsync(Path.Combine(root, "OfflineBlink.ino"),
            "#include <OfflineProbe.h>\nvoid setup() { pinMode(PROBE_LED, OUTPUT); }\nvoid loop() {}\n");
        var acl = new FileInfo(metadata).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var report = await arduino.BuildAsync(root);
        await File.WriteAllTextAsync(Path.Combine(evidence, "compile.log"), report.Log);
        if (!report.Success)
        {
            throw new InvalidOperationException(report.Log);
        }
        var inventory = Directory.EnumerateFiles(Path.Combine(data, "arduino", "r"), "inventory.yaml", SearchOption.AllDirectories).Single();
        var id = WindowsFileIdentity.Read(inventory);
        if (id is null || new FileInfo(inventory).Length == 0)
        {
            throw new InvalidOperationException("Missing CLI identity");
        }
        var config = Path.Combine(Directory.GetParent(inventory)!.Parent!.FullName, "cli-config.json");
        var previous = Path.Combine(evidence, "old-config.json");
        if (!CreateHardLink(previous, config, 0))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        var preview = await arduino.PreviewAsync(root);
        if (WindowsFileIdentity.Read(config) == WindowsFileIdentity.Read(previous))

        {
            throw new InvalidOperationException("CLI configuration written through an existing hard link");
        }
        var command = await arduino.CompilationCommandAsync(root);
        if (preview.Bytes <= 0 || command.Arguments.Length == 0 || WindowsFileIdentity.Read(inventory) != id)

        {
            throw new InvalidOperationException("Warm offline query, preview or compilation database failed");
        }
        if (new FileInfo(metadata).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access) != acl)

        {
            throw new InvalidOperationException("Library metadata retained query permissions");
        }
        Console.WriteLine($"PASS offline Arduino query, real AVR build, upload preview ({preview.Bytes} bytes), compilation database and ACL cleanup");

        // 多重硬链接不能经 CLI 元数据查询获得临时授权，也不能静默改用普通进程。
        var alias = Path.Combine(evidence, "outside.properties");
        if (!CreateHardLink(alias, metadata, 0))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        try
        {
            await arduino.PreviewAsync(root);
            throw new InvalidOperationException("Hard-linked library metadata accepted");
        }
        catch (StudioXException error) when (error.Code == "PATH_LINK")
        {
            Console.WriteLine("PASS hard-linked metadata refused before query");
        }
        finally
        {
            File.Delete(alias);
        }

        var outside = Path.Combine(evidence, "external.h");
        await File.WriteAllTextAsync(outside, "#define LEAK 0\n");
        var entry = Path.Combine(root, "OfflineBlink.ino");
        var valid = await File.ReadAllTextAsync(entry);
        try
        {
            await File.WriteAllTextAsync(entry, "#include \"" + outside.Replace('\\', '/') + "\"\n" + valid);
            await arduino.BuildAsync(root);
            throw new InvalidOperationException("External AVR include accepted");
        }
        catch (StudioXException error) when (error.Code == "ARDUINO_INPUT")
        {
            if (File.Exists(PathBoundary.Resolve(root, ArduinoBuildReceipt.RelativePath)))

            {
                throw new InvalidOperationException("Stale upload receipt after denied include");
            }
            Console.WriteLine("PASS AVR direct external include refused and stale upload receipt removed");
        }
        finally
        {
            await File.WriteAllTextAsync(entry, valid);
        }
    }
}
