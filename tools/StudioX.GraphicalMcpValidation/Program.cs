using System.Text.Json;
using StudioX.Application;
using StudioX.Application.Mcp;
using StudioX.Engine;
using StudioX.Foundation;

// 使用真实的内置 MCP 服务与客户端，授权器只允许本测试隔离工程的指定写入。无工具链、探针和模型。
if (args.Length != 1 || Path.Exists(args[0]))
{
    throw new ArgumentException("请指定尚不存在的隔离输出目录。");
}
var area = Directory.CreateDirectory(args[0]).FullName;
var root = Directory.CreateDirectory(Path.Combine(area, "图形 工程")).FullName;
string FileAt(string relative) => PathBoundary.Resolve(root, relative);
async Task Write(string relative, string text)
{
    var file = FileAt(relative);
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    await File.WriteAllTextAsync(file, text);
}
const string marker = "Test.ioc";
const string source = "Core/Src/main.c";
const string configuration = """
    Mcu.CPN=STM32F103C8T6
    ProjectManager.ProjectName=Test
    ProjectManager.KeepUserCode=true
    RCC.SYSCLKFreq_VALUE=72000000
    Mcu.IP0=USART1
    PA9.Signal=USART1_TX
    USART1.BaudRate=115200
    # DO_NOT_EMIT_CONFIGURATION
    """;
const string code = """
    UART_HandleTypeDef huart1;
    /* USER CODE BEGIN 3 */
    DO_NOT_EMIT_HISTORY();
    /* USER CODE END 3 */
    """;
const string cmake = "cmake_minimum_required(VERSION 3.22)\nproject(Test)\nadd_executable(Test Core/Src/main.c)\n";
var project = new ProjectManifest(1, "Test", "", "", "", "STM32F103C8T6", "", CubeMxImportService.ToolsetId,
    CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId, ProjectKind.CubeMx,
    new(marker, "cmake/gcc-arm-none-eabi.cmake", null));
await JsonStore.WriteAsync(FileAt(".studiox/project.json"), project);
await Write("CMakeLists.txt", cmake);
await Write("cmake/gcc-arm-none-eabi.cmake", "");
await Write("cmake/stm32cubemx/CMakeLists.txt", "");
await Write(marker, configuration);
await Write(source, code);
await Write("Application/motor.c", "void motor(void) {}\n");
await Write("Application/inc/motor.h", "void motor(void);\n");
await using var services = new WorkbenchService(Path.Combine(area, "empty-runtime"), Path.Combine(area, "data"));
var authorization = new Authorizer(root);
var dirty = false;
await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, root, authorization,
    () => Task.FromResult(dirty), includePlugins: false));
var checks = 0;
void Verify(bool result, string message)
{
    if (!result)
    {
        throw new InvalidOperationException(message);
    }
    Console.WriteLine("PASS " + message);
    checks++;
}
async Task<JsonElement> Call(string tool, object? parameters = null, string? expectedError = null)
{
    var json = await session.CallToolAsync(tool, JsonSerializer.Serialize(parameters ?? new
    {
    }));
    if (json.Contains("DO_NOT_EMIT") || json.Contains(JsonEncodedText.Encode(area).ToString(), HostPlatform.PathComparison))

    {
        throw new InvalidOperationException("MCP 返回了历史正文或宿主路径。");
    }
    var data = JsonSerializer.Deserialize<JsonElement>(json);
    if (expectedError == null ? data.TryGetProperty("error", out _) : !json.Contains(expectedError, StringComparison.Ordinal))

    {
        throw new InvalidOperationException(tool + " " + json);
    }
    return data;
}
var tools = (await session.ListToolsAsync()).Select(t => t.Name).ToHashSet();
Verify(new[] { "graphical_resources", "graphical_changes", "graphical_sources_preview", "graphical_sources_apply",
        "project_checkpoint_restore" }.All(tools.Contains), "真实 MCP 会话列出图形工程工具和检查点");
var context = await Call("hardware_context");
var graphical = context.GetProperty("graphical");
Verify(!context.GetProperty("hardwareProbed").GetBoolean() && graphical.GetProperty("resources").GetString() == "graphical_resources" &&
    graphical.GetProperty("changes").GetString() == "graphical_changes" &&
    graphical.GetProperty("sources").GetString() == "graphical_sources_preview", "hardware_context 发现图形工程工具且不探测硬件");
var resources = await Call("graphical_resources", new { symbol = "huart1" });
Verify(resources.GetProperty("availability").GetString() == "unknown" && resources.GetProperty("resources").EnumerateArray()
    .Any(row => row.GetProperty("name").GetString() == "USART1" && row.GetProperty("value").GetString()!.Contains("115200") &&
        row.GetProperty("locations").EnumerateArray().Any(loc => loc.GetProperty("path").GetString() == source)),
    "句柄关联到串口声明和真实源文件位置");
await Write(marker, configuration.Replace("STM32F103C8T6", "STM32F407ZGT6", StringComparison.Ordinal));
await Call("graphical_resources", new { symbol = "huart1" }, "CUBEMX_CHANGED");
var stale = await Call("graphical_changes");
Verify(!stale.GetProperty("project").GetProperty("targetCurrent").GetBoolean() &&
    !stale.GetProperty("project").GetProperty("download").GetBoolean(), "切换器件后不混用旧工程身份与新配置");
await Write(marker, configuration);
var pins = await Call("graphical_resources", new { symbol = "PA9" });
Verify(pins.GetProperty("resources")[0].GetProperty("value").GetString()!.Contains("USART1_TX"), "引脚复用按标识符查询");
Verify((await Call("graphical_resources", new
{
    offset = 1000
})).GetProperty("resources").GetArrayLength() == 0,
    "超过分页末尾不重复已有数据");
await Call("graphical_changes", new { offset = -1 }, "GRAPHICAL_QUERY");
Verify(!(await Call("graphical_changes")).GetProperty("hasSnapshot").GetBoolean(), "只读检查不会隐式创建恢复点");
await services.GraphicalProjects.Snapshots.CaptureAsync(root);
await Write(marker, configuration.Replace("72000000", "64000000").Replace("USART1_TX", "GPIO_Output"));
await Write(source, code.Replace("DO_NOT_EMIT_HISTORY();", ""));
var changes = await Call("graphical_changes");
Verify(changes.GetProperty("atRisk").GetInt32() == 1 && changes.GetProperty("fileCount").GetInt32() == 2 &&
    changes.GetProperty("impactCount").GetInt32() >= 2 && changes.GetProperty("files")[0].GetProperty("path").GetString() == source,
    "再生成后可读时钟、引脚和用户区风险，不返回快照正文");
var request = new { enabled = true, directories = new[] { "Application" }, definitions = new[] { "MOTOR_COUNT=2" } };
const string preview = "graphical_sources_preview";
const string apply = "graphical_sources_apply";
const string restore = "project_checkpoint_restore";
string settingsPath = FileAt(GraphicalSources.RelativePath);
Task<JsonElement> Save(string id, string? error = null) => Call(apply, new { preview_id = id }, error);
async Task<string> Prepare() => (await Call(preview, request)).GetProperty("preview_id").GetString()!;
async Task<JsonElement> Checkpoints() => (await Call("project_checkpoint_list")).GetProperty("checkpoints");
var first = await Call(preview, request);
Verify(first.GetProperty("sourceCount").GetInt32() == 1 && first.GetProperty("missingFromLastDatabase").GetInt32() == 1 &&
    first.GetProperty("includes").EnumerateArray().Any(item => item.GetString() == "Application/inc") &&
    authorization.Requests.Count == 0 && !File.Exists(settingsPath), "源码预览只读，列出头文件目录和上次未登记的源文件");
await Call(preview, new { enabled = true, directories = new[] { "../external" } }, "GRAPHICAL_SOURCES");
var id = await Prepare();
await Save(first.GetProperty("preview_id").GetString()!, "GRAPHICAL_CHANGED");
Verify(authorization.Requests.Count == 0, "过期句柄在询问权限前拒绝");
await Save(id, "MCP_APPROVAL_DENIED");
Verify(authorization.Requests.Single().Permission == StudioXMcpPermission.FileWrite && !File.Exists(settingsPath) &&
    (await Checkpoints()).GetArrayLength() == 0, "未授权时不写配置、不留检查点");
authorization.Write = true;
dirty = true;
await Save(id, "MCP_UNSAVED_FILES");
dirty = false;
Verify(authorization.Requests.Count == 1, "修改未保存时不进入写入授权");
authorization.OnRequest = () => dirty = true;
await Save(id, "MCP_UNSAVED_FILES");
dirty = false;
authorization.OnRequest = null;
Verify(!File.Exists(settingsPath), "授权期间出现草稿也不覆盖");
await Write("Application/new.c", "int x;\n");
await Save(id, "GRAPHICAL_CHANGED");
Verify(!File.Exists(settingsPath), "预览后源文件集变化拒绝保存");
id = await Prepare();
await using (var another = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, root, authorization, includePlugins: false)))
{
    var result = await another.CallToolAsync(apply, JsonSerializer.Serialize(new
    {
        preview_id = id
    }));
    Verify(result.Contains("GRAPHICAL_CHANGED") && !File.Exists(settingsPath), "预览句柄不能转交同工程的其他会话");
}
var changed = GraphicalSourcesSettings.Default with { Definitions = ["USER_CHANGE=1"] };
await JsonStore.WriteAsync(settingsPath, changed);
await Save(id, "GRAPHICAL_SOURCES_CHANGED");
Verify((await GraphicalSources.ReadAsync(root)).Definitions.SequenceEqual(changed.Definitions) &&
    (await Checkpoints()).GetArrayLength() == 0, "设置已被人工修改时拒绝覆盖和创建检查点");
File.Delete(settingsPath);
id = await Prepare();
using (services.Builds.AcquireMaintenance())
{
    await Save(id, "BUILD_BUSY");
}
Verify(!File.Exists(settingsPath), "构建租约阻止并发应用");
await Write(".build/studiox-build-receipt.json", "old");
var applied = await Save(id);
var saved = await GraphicalSources.ReadAsync(root);
Verify(applied.GetProperty("saved").GetBoolean() && saved.Enabled && saved.Definitions.SequenceEqual(request.definitions) &&
    !File.Exists(FileAt(".build/studiox-build-receipt.json")) && File.ReadAllText(FileAt("CMakeLists.txt")) == cmake,
    "授权应用只写独立设置，撤销旧固件凭据并保留厂商 CMake");
await Save(id, "GRAPHICAL_CHANGED");
var checkpoint = (await Checkpoints())[0];
Verify(checkpoint.GetProperty("tool").GetString() == apply && checkpoint.GetProperty("files")[0].GetProperty("path").GetString() ==
    GraphicalSources.RelativePath, "预览句柄不可重放，检查点绑定配置文件");
Verify((await Save(await Prepare())).GetProperty("unchanged").GetBoolean() &&
    (await Checkpoints()).GetArrayLength() == 1, "相同配置不重复创建检查点");
var undo = new { id = checkpoint.GetProperty("id").GetString() };
await Call(restore, undo, "MCP_APPROVAL_DENIED");
Verify(File.Exists(settingsPath) && authorization.Requests.Last().Permission == StudioXMcpPermission.CheckpointRestore,
    "写配置权限不隐含检查点恢复授权");
authorization.Restore = true;
var original = await File.ReadAllBytesAsync(settingsPath);
await File.AppendAllTextAsync(settingsPath, " ");
await Call(restore, undo, "CHECKPOINT_CONFLICT");
Verify(File.ReadAllBytes(settingsPath).Length == original.Length + 1, "撤回保留用户后续改动");
await File.WriteAllBytesAsync(settingsPath, original);
await Write(".build/studiox-build-receipt.json", "after-build");
await Write(".build/studiox-memory.json", "after-build");
Verify((await Call(restore, undo)).GetProperty("restored").GetBoolean() && !File.Exists(settingsPath) &&
    File.ReadAllText(FileAt("CMakeLists.txt")) == cmake, "单独授权撤回后恢复到无设置文件状态");
Verify(!File.Exists(FileAt(".build/studiox-build-receipt.json")) && !File.Exists(FileAt(".build/studiox-memory.json")),
    "撤回设置同时撤销应用后新建的固件凭据和内存快照");
await Call(restore, undo, "CHECKPOINT_MISSING");
Verify(!File.Exists(settingsPath), "已撤回句柄不可再次使用");
Console.WriteLine($"PASS {checks} checks, offline MCP only");

internal sealed class Authorizer(string project) : IStudioXMcpAuthorizer
{
    internal bool Write
    {
        get; set;
    }
    internal bool Restore
    {
        get; set;
    }
    internal Action? OnRequest
    {
        get; set;
    }
    internal List<StudioXMcpApprovalRequest> Requests { get; } = [];
    public Task<bool> ApproveAsync(StudioXMcpApprovalRequest request, CancellationToken token)
    {
        if (request.Project != project)
        {
            throw new InvalidOperationException("授权目标错误");
        }
        Requests.Add(request);
        OnRequest?.Invoke();
        return Task.FromResult(request.Tool switch
        {
            "graphical_sources_apply" => Write && request.Permission == StudioXMcpPermission.FileWrite,
            "project_checkpoint_restore" => Restore && request.Permission == StudioXMcpPermission.CheckpointRestore,
            _ => false
        });
    }
}
