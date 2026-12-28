using System.Text.Json;
using StudioX.Application;
using StudioX.Application.Mcp;
using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

if (args is ["--zephyr", var runtime, var packDirectory, var outputDirectory])
{
    await BuildVerificationChecks.ZephyrAsync(runtime, packDirectory, outputDirectory, Check);
    return;
}

if (args.Length is not (4 or 5))

{
    throw new ArgumentException("参数：工具运行时、能构建的 SDCC 工程夹具、AG32 逻辑工程夹具、全新隔离输出目录、可选的 Arduino AVR 隔离运行时。");
}
var root = Path.GetFullPath(args[3]);
if (Directory.Exists(root))
{
    throw new IOException("请提供全新的输出目录。");
}
Directory.CreateDirectory(root);
var project = Path.Combine(root, "sdcc");
var rtl = Path.Combine(root, "rtl");
CopyFixture(args[1], project);
CopyFixture(args[2], rtl);
var access = new AgentAccessService(Path.Combine(root, "data"));
var binding = AgentAccessService.ProjectBinding(project);
await access.SaveAsync(project, AgentAccessMode.FullAccess);
Check(binding != null && await access.LoadAsync(project.ToUpperInvariant()) == AgentAccessMode.FullAccess, "同一工程的授权可跨会话使用");
Directory.Move(project, Path.Combine(root, "prior-sdcc"));
CopyFixture(args[1], project);
Check(await access.LoadAsync(project) == AgentAccessMode.Review, "同路径替换工程时不继承自动授权");
try
{
    await access.SaveAsync(project, AgentAccessMode.FullAccess, expectedBinding: binding);
    throw new InvalidOperationException("旧工程的延迟写入不应覆盖新工程的授权。");
}
catch (StudioXException error) when (error.Code == "AGENT_PROJECT_CHANGED")
{
    Check(await access.LoadAsync(project) == AgentAccessMode.Review, "拒绝已切换工程的延迟授权");
}
var authorizer = new Authorizer();
await using var services = new WorkbenchService(args[0], Path.Combine(root, "data"));
var repair = Path.Combine(root, "repair");
CopyFixture(args[1], repair);
await AgentRecoveryChecks.RunAsync(services, repair);
var unsavedAt = int.MaxValue;
var checks = 0;
await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, project, authorizer,
    () => Task.FromResult(++checks >= unsavedAt), includePlugins: false));
Check((await session.ListToolsAsync()).Any(t => t.Name == "project_verify"), "真实 MCP 会话发现 project_verify");
const string simulate = "{\"simulate\":true}";
var denied = await session.CallToolAsync("project_verify", simulate);
Check(denied.Contains("MCP_APPROVAL_DENIED") && authorizer.Last is { Tool: "project_verify", Permission: StudioXMcpPermission.Build }
    && !Directory.Exists(Path.Combine(project, ".build")), "未授权时不构建或仿真");
authorizer.Allow = true;
unsavedAt = 1;
Check((await session.CallToolAsync("project_verify", "{}")).Contains("MCP_UNSAVED_FILES"), "拒绝未保存文件");
unsavedAt = int.MaxValue;
var success = await RunAsync("default", session, "project_verify");
Check(success.GetProperty("Success").GetBoolean() && success.GetProperty("simulation").GetProperty("status").GetString() == "not_requested"
    && success.GetProperty("build").GetProperty("artifacts").EnumerateArray().Any(file => File.Exists(file.GetString())),
    "默认离线构建产物存在且未请求仿真");
checks = 0;
unsavedAt = 3;
var stale = await RunAsync("stale", session, "project_verify", simulate);
Check(stale.GetProperty("stale").GetBoolean() && !stale.GetProperty("Success").GetBoolean()
    && stale.GetProperty("simulation").GetProperty("status").GetString() == "skipped", "构建期间出现编辑改动，跳过仿真");
unsavedAt = int.MaxValue;
var unavailable = await RunAsync("unavailable", session, "project_verify", simulate);
Check(unavailable.GetProperty("build").GetProperty("Success").GetBoolean() &&
    unavailable.GetProperty("status").GetString() == "incomplete" && !unavailable.GetProperty("Success").GetBoolean() &&
    unavailable.GetProperty("simulation").GetProperty("code").GetString() == "HDL_PROJECT", "显式要求的 RTL 不可用时不报通过");

var main = Path.Combine(project, "src", "main.c");
var original = await File.ReadAllTextAsync(main);
var details = await BuildDetailsService.ReadAsync(project);
Check(details.SourceStamp.Length > 0, "构建统计仍可读取同一份输入凭据");
await BuildVerificationChecks.NativeAsync(services, project, root, Check);
if (args.Length == 5)
{
    await BuildVerificationChecks.ArduinoAsync(args[4], root, Check);
}
await File.AppendAllTextAsync(main, "\nvoid broken(void) { missing_variable = 1; }\n");
try
{
    await BuildDetailsService.RequireCurrentInputsAsync(project);
    throw new InvalidOperationException("变更源码后仍接受旧凭据。");
}
catch (StudioXException error) when (error.Code == "BUILD_HISTORY_STALE")
{
    Check(true, "轻量输入检查拒绝变更源码后的旧凭据");
}
foreach (var tool in new[] { "project_build", "project_verify" })
{
    var failure = await RunAsync(tool + "-failed", session, tool, tool == "project_build" ? "{}" : simulate);
    var diagnostic = failure.GetProperty("diagnostics").EnumerateArray().FirstOrDefault();
    Check(!failure.GetProperty("Success").GetBoolean() && diagnostic.ValueKind == JsonValueKind.Object &&
        diagnostic.GetProperty("path").GetString() == "src/main.c" && diagnostic.GetProperty("line").GetInt32() > 0 &&
        diagnostic.GetProperty("message").GetString()!.Contains("missing_variable") &&
        (tool == "project_build" || failure.GetProperty("simulation").GetProperty("status").GetString() == "skipped"),
        tool + " 返回真实 SDCC 错误位置，构建失败不触发仿真");
}
var status = await RunAsync("status", session, "project_operation_status");
Check(status.GetProperty("state").GetString() == "failed" && status.GetProperty("tool").GetString() == "project_verify",
    "状态跟踪以联合结果为准");
var page = await RunAsync("page", session, "project_build_log");
Check(page.GetProperty("text").GetString()!.Contains("missing_variable"), "保留原始编译日志");

await File.WriteAllTextAsync(main, original);
await File.AppendAllTextAsync(Path.Combine(project, "CMakeLists.txt"),
    "\nexecute_process(COMMAND \"${CMAKE_COMMAND}\" -E sleep 5)\n");
var running = session.CallToolAsync("project_verify", simulate);
using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
{
    while (true)
    {
        await Task.Delay(35, timeout.Token);
        using var observed = JsonDocument.Parse(await session.CallToolAsync("project_operation_status", "{}", timeout.Token));
        if (observed.RootElement.GetProperty("state").GetString() != "running")
        {
            continue;
        }
        var id = observed.RootElement.GetProperty("operationId").GetString();
        await session.CallToolAsync("project_operation_cancel", JsonSerializer.Serialize(new
        {
            operationId = id
        }), timeout.Token);
        break;
    }
}
try
{
    await running;
}
catch (OperationCanceledException)
{ /* 工具取消可通过 MCP 取消异常或错误响应上报。 */
}
var canceled = await RunAsync("canceled", session, "project_operation_status");
Check(canceled.GetProperty("state").GetString() == "canceled", "取消验证后统一状态为已取消");
var afterCancel = await session.CallToolAsync("project_build_log", "{}");
Check(canceled.GetProperty("logPath").ValueKind == JsonValueKind.Null && !afterCancel.Contains("missing_variable") &&
    (afterCancel.Contains("MCP_BUILD_LOG_MISSING") || afterCancel.Contains("offsetBytes")),
    "取消后不能拿上一轮的编译错误作为本次日志");

await using var hdlSession = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, rtl, authorizer, includePlugins: false));
const string bench = "sim/tb_verify.v";
var settings = new HdlSimulationSettings(1, ["logic/verify.v"], ["logic"], [], bench, "tb_verify", 30, 2);
Directory.CreateDirectory(Path.Combine(rtl, "sim"));
Directory.CreateDirectory(Path.Combine(rtl, "logic"));
await File.WriteAllTextAsync(Path.Combine(rtl, "logic/verify.v"),
    "module gate(input wire a, output wire y); assign y = a; endmodule\n");

var pass = await SimulateAsync("rtl-pass", "#5; a=1; #2; if(!y) $fatal(1, \"broken\"); $finish;");
await AgentRecoveryChecks.CheckSettingsAsync(services, rtl, settings);
Check(pass.GetProperty("Success").GetBoolean() && pass.GetProperty("signalCount").GetInt32() >= 2 &&
    File.Exists(pass.GetProperty("VcdPath").GetString()) && File.Exists(pass.GetProperty("LogPath").GetString()), "真实 RTL testbench 正常完成并有变化");
var fail = await SimulateAsync("rtl-error", "#2; a=1; $error(\"early\"); repeat(1800) $display(\"padding\"); #1; $finish;");
Check(!fail.GetProperty("Success").GetBoolean() && fail.GetProperty("diagnostic").GetProperty("path").GetString() == bench &&
    fail.GetProperty("diagnostic").GetProperty("message").GetString()!.Contains("early") &&
    !fail.GetProperty("log").GetString()!.Contains("early"), "识别退出码 0 且被长输出淹没的 $error");
var limited = await SimulateAsync("rtl-limited", "#5; a=1; #45; $finish;");
Check(!limited.GetProperty("Success").GetBoolean() && limited.GetProperty("ReachedTimeLimit").GetBoolean(), "波形时长截断不报通过");
var quiet = await SimulateAsync("rtl-quiet", "#5; $finish;");
Check(!quiet.GetProperty("Success").GetBoolean() && quiet.GetProperty("code").GetString() == "HDL_SIM_NO_EVIDENCE",
    "无信号变化不报通过");
var stop = await SimulateAsync("rtl-stop", "#5; a=1; #2; $stop;");
Check(!stop.GetProperty("Success").GetBoolean(), "$stop 不视为完整完成");
var displayFail = await SimulateAsync("rtl-display-fail", "#2; a=1; #2; assert(!y) else $display(\"TEST FAILED\"); #1; $finish;");
Check(!displayFail.GetProperty("Success").GetBoolean(), "识别使用 $display 报告失败的断言");
var displayPass = await SimulateAsync("rtl-display-pass", "#2; a=1; #2; $display(\"FAILURES: 0\"); #1; $finish;");
Check(displayPass.GetProperty("Success").GetBoolean(), "失败计数为 0 不误报失败");
await WriteBenchAsync("#5; $fatal(1, \"expected_fatal\");");
Check((await hdlSession.CallToolAsync("ag32_logic_simulate", "{}")).Contains("HDL_SIM_FAILED"), "独立仿真保留 $fatal 原始错误");
await WriteBenchAsync("forever begin a=~a; end");
Check((await hdlSession.CallToolAsync("ag32_logic_simulate", "{}")).Contains("HDL_SIM_TIMEOUT"), "实际运行超时不报通过");
Check(!services.Debugger.IsActive && authorizer.Requests.All(r => r.Permission == StudioXMcpPermission.Build), "无硬件会话或部署权限");

async Task WriteBenchAsync(string body)
{
    var code = "\u0060timescale 1ns/1ps\nmodule tb_verify;\nreg a=0; wire y; gate dut(a,y);\ninitial begin\n" +
        body + "\nend\nendmodule\n";
    await File.WriteAllTextAsync(Path.Combine(rtl, bench), code);
    await services.HdlWorkflow.SaveSimulationAsync(rtl, settings);
}

async Task<JsonElement> SimulateAsync(string name, string body)
{
    await WriteBenchAsync(body);
    return await RunAsync(name, hdlSession, "ag32_logic_simulate");
}

async Task<JsonElement> RunAsync(string name, StudioXMcpSession mcp, string tool, string parameters = "{}")
{
    var text = await mcp.CallToolAsync(tool, parameters);
    await File.WriteAllTextAsync(Path.Combine(root, name + ".json"), text);
    if (text.Length > 32_000)
    {
        throw new InvalidOperationException("响应超出内置 Agent 工具预算。");
    }
    using var result = JsonDocument.Parse(text);
    return result.RootElement.Clone();
}

static void Check(bool value, string text)
{
    if (!value)
    {
        throw new InvalidOperationException(text);
    }
    Console.WriteLine("PASS " + text);
}

static void CopyFixture(string source, string target)
{
    var input = new DirectoryInfo(source);
    if ((input.Attributes & FileAttributes.ReparsePoint) != 0 ||
        target.StartsWith(input.FullName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))

    {
        throw new InvalidOperationException("隔离夹具目录无效。");
    }
    Directory.CreateDirectory(target);
    foreach (var entry in input.EnumerateFileSystemInfos())
    {
        if (entry.Name is ".git" or ".build" || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            continue;
        }
        var path = Path.Combine(target, entry.Name);
        if (entry is DirectoryInfo)
        {
            CopyFixture(entry.FullName, path);
        }
        else
        {
            File.Copy(entry.FullName, path);
        }
    }
}

internal sealed class Authorizer : IStudioXMcpAuthorizer
{
    public bool Allow
    {
        get; set;
    }
    public List<StudioXMcpApprovalRequest> Requests { get; } = [];
    public StudioXMcpApprovalRequest? Last => Requests.LastOrDefault();
    public Task<bool> ApproveAsync(StudioXMcpApprovalRequest request, CancellationToken token)
    {
        Requests.Add(request);
        return Task.FromResult(Allow && request.Permission == StudioXMcpPermission.Build);
    }
}
