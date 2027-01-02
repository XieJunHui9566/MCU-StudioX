using System.Text.Json;
using StudioX.Engine;
using StudioX.Foundation;

if (args.Length < 2)
{
    throw new ArgumentException("runtime new-output-directory [vendor-export ...]");
}
var area = Path.GetFullPath(args[1]);
if (Directory.Exists(area))
{
    throw new InvalidOperationException("Select a fresh validation directory.");
}
var data = Path.Combine(area, "data");
Directory.CreateDirectory(data);
var tools = new ToolsetCatalog(Path.Combine(args[0], "toolsets"), data);
var builds = new BuildService(tools, userDataDirectory: data);
var importer = new CubeMxImportService(tools, builds);
var root = Path.Combine(area, "重新生成 工程");
string Local(string relative) => PathBoundary.Resolve(root, relative);
void Put(string relative, string text)
{
    var path = Local(relative);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, text);
}
static void Check(bool result, string message)
{
    if (!result)
    {
        throw new InvalidOperationException(message);
    }
    Console.WriteLine("PASS " + message);
}
static async Task Reject(Func<Task> action, string message)
{
    try
    {
        await action();
    }
    catch (StudioXException)
    {
        Console.WriteLine("PASS " + message);
        return;
    }
    throw new InvalidOperationException(message);
}
async Task Build(string stage)
{
    var report = await builds.BuildAsync(root);
    await File.WriteAllTextAsync(Path.Combine(area, stage + ".log"), report.Log);
    if (!report.Success)
    {
        throw new InvalidOperationException(report.Log);
    }
    Check(report.Artifacts.Any(p => p.EndsWith(".elf") && File.Exists(p)) &&
        File.Exists(Local(".build/studiox-build-receipt.json")), stage + " GCC ELF and receipt");
}

const string cmake = """
    cmake_minimum_required(VERSION 3.24)
    project(UserFiles LANGUAGES C)
    add_executable(main main.c Application/known.c)
    target_link_options(main PRIVATE -nostdlib -Wl,-e,main)
    target_compile_definitions(main PRIVATE STM32F103xB)
    add_subdirectory(cmake/stm32cubemx)
    """;
Put("App.ioc", "Mcu.CPN=STM32F103C8T6\nProjectManager.ProjectName=App\n");
Put("cmake/gcc-arm-none-eabi.cmake", """
    set(CMAKE_SYSTEM_NAME Generic)
    set(CMAKE_SYSTEM_PROCESSOR arm)
    set(CMAKE_C_COMPILER arm-none-eabi-gcc)
    set(CMAKE_TRY_COMPILE_TARGET_TYPE STATIC_LIBRARY)
    set(CMAKE_EXECUTABLE_SUFFIX_C .elf)
    set(CMAKE_C_FLAGS "-mcpu=cortex-m3 -mthumb")
    """);
Put("CMakeLists.txt", cmake);
Put("cmake/stm32cubemx/CMakeLists.txt", "target_compile_definitions(main PRIVATE PIN=1)\n");
Put("main.c", "#include \"motor.h\"\nint main(void) { motor(); while (1) { } }\n");
Put("Application/known.c", "int known(void){ return 4; }\n");
Put("Application/lib folder/motor.c", "#include \"motor.h\"\nint motor(void) {return LEVEL + PIN;}\n");
Put("BSP/include/motor.h", "int motor(void);\n");
await importer.ImportAsync(root);
var initial = await GraphicalSources.ReadAsync(root);
Check(!initial.Enabled && !File.Exists(Local(GraphicalSources.RelativePath)), "default is opt-in");
var settings = new GraphicalSourcesSettings(true, ["Application", "Application/lib folder", "BSP", "Components"], ["LEVEL=7"]);
foreach (var unsafePath in new[] { "../root", ".studiox", ".build", "build/tmp", "A;B", "a/$<x>", "D:/temp", "CMSIS" })

{
    await Reject(() => GraphicalSources.PreviewAsync(root, settings with { Directories = [unsafePath] }), "blocked " + unsafePath);
}
foreach (var macro in new[] { "A=1)include(x)", "A=B;C", "-O3", "A=@file" })

{
    await Reject(() => GraphicalSources.PreviewAsync(root, settings with { Definitions = [macro] }), "blocked " + macro);
}
await Reject(() => GraphicalSources.SaveAsync(root, settings, onWritten: _ => throw new StudioXException("CHECKPOINT", "test")),
    "checkpoint failure rejects save");
Check(!File.Exists(Local(GraphicalSources.RelativePath)), "failed checkpoint rolls back settings");
IReadOnlyList<ProjectFileDelta>? changes = null;
var plan = await GraphicalSources.SaveAsync(root, settings, expected: initial, onWritten: list => changes = list);
Check(changes is [{ Before: null, After: not null }] && plan.Sources.Length == 2 &&
    plan.MissingDirectories.SequenceEqual(["Components"]) && plan.IncludeDirectories.SequenceEqual(["BSP/include"]), "deduplicated settings and checkpoint");
await Reject(() => GraphicalSources.SaveAsync(root, initial, expected: initial), "stale edits rejected");
await Build("initial");
Check(File.ReadAllText(Local("CMakeLists.txt")) == cmake, "original CMake untouched");
Put("Components/add.c", "int add(void) { return LEVEL; }\n");
Put("cmake/stm32cubemx/CMakeLists.txt", "target_compile_definitions(main PRIVATE PIN=3)\n");
await Build("regenerated");
using (var db = JsonDocument.Parse(File.ReadAllText(Local(".build/compile_commands.json"))))
{
    var rows = db.RootElement.EnumerateArray().ToArray();
    Check(rows.Count(r => r.GetProperty("file").GetString()!.EndsWith("known.c")) == 1 &&
        rows.Any(r => r.GetProperty("file").GetString()!.EndsWith("add.c") && r.GetProperty("command").GetString()!.Contains("PIN=3")),
        "regenerated configuration includes new source once");
}
var cold = await builds.ConfigureForEditorAsync(root);
var warm = await builds.ConfigureForEditorAsync(root);
Check(cold.Success && warm.Success && warm.ExitCode == null, "unchanged managed sources reuse the editor configuration");
File.Move(Local("Components/add.c"), Local("Components/moved.c"));
var moved = await builds.ConfigureForEditorAsync(root);
var commands = File.ReadAllText(Local(".build/compile_commands.json"));
Check(moved.Success && moved.ExitCode == 0 && commands.Contains("moved.c") && !commands.Contains("add.c"),
    "rename invalidates the cached editor configuration");
File.Move(Local("Components/moved.c"), Local("Components/moved.c.disabled"));
await Build("removed");
Check(!File.ReadAllText(Local(".build/compile_commands.json")).Contains("moved.c"), "removed user source leaves the build graph");
await GraphicalSources.SaveAsync(root, initial, expected: settings);
Check(!File.Exists(Local(".build/studiox-build-receipt.json")), "setting changes invalidate firmware");
Put("main.c", "int main(void){while (1){}}\n");
await Build("disabled");
Check(!File.ReadAllText(Local(".build/compile_commands.json")).Contains("motor.c"), "disabling removes overlay");
await GraphicalSources.SaveAsync(root, new(true, ["UserFilesNotCreatedYet"], []));
Check((await builds.ConfigureAsync(root)).Success, "empty future directory is allowed");

// 多目标要求指定固件。其他可执行程序中独有的文件不能冒充本目标的输入。
const string extra = "\nadd_executable(auxiliary helper.c)\ntarget_compile_definitions(auxiliary PRIVATE STM32F103xB)\n";
Put("helper.c", "int main(void) { while (1) {} }\n");
Put("CMakeLists.txt", cmake + extra);
await GraphicalSources.SaveAsync(root, settings);
var ambiguous = await builds.ConfigureAsync(root);
Check(!ambiguous.Success && ambiguous.Log.Contains("select one executable"), "ambiguous target rejected");
await GraphicalSources.SaveAsync(root, settings with { Target = "main" });
var selected = await builds.ConfigureAsync(root);
Check(selected.Success, "explicit executable selected");
Put("CMakeLists.txt", (cmake + extra).Replace("main.c Application/known.c", "main.c", StringComparison.Ordinal)
    .Replace("auxiliary helper.c", "auxiliary helper.c Application/known.c", StringComparison.Ordinal));
await Reject(() => builds.ConfigureAsync(root), "an unrelated executable cannot satisfy managed source registration");
for (var i = 2; i < args.Length; ++i)
{
    var fixture = Path.GetFullPath(args[i]);
    root = Path.Combine(area, "厂商 " + i);
    if (root.StartsWith(fixture + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))

    {
        throw new InvalidOperationException("Output within fixture.");
    }
    void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if (file.Name is ".build" or ".studiox" or ".git")
            {
                continue;
            }
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidOperationException("Linked fixture.");
            }
            var target = Path.Combine(destination, file.Name);
            if (file is DirectoryInfo)
            {
                Copy(file.FullName, target);
            }
            else
            {
                File.Copy(file.FullName, target);
            }
        }
    }
    Copy(fixture, root);
    var vendor = (await new ProjectDirectoryInspector(importer).InspectAsync(root)).Vendor
        ?? throw new InvalidOperationException("Missing vendor configuration");
    var preview = await VendorProjectService.PreviewAsync(root, vendor);
    var imported = await VendorProjectService.ImportAsync(root, preview);
    Put("Application/SXTest/include/probe.h", "int sx_probe(void);\n");
    Put("Application/SXTest/probe.c", "#include \"probe.h\"\nint sx_probe(void) { return SX_VALUE; }\n");
    await GraphicalSources.SaveAsync(root, new(true, ["Application/SXTest"], ["SX_VALUE=3"]));
    await Build(i + "-" + imported.DeviceId);
}
