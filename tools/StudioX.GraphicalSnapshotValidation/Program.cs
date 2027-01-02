using System.Text;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;

if (args.Length is not (1 or 2) || Path.Exists(args[0]))
{
    throw new ArgumentException("请指定尚不存在的隔离输出目录，可附内置 Git 运行时目录。");
}
var area = Directory.CreateDirectory(args[0]).FullName;
var data = Path.Combine(area, "data");
var service = new GraphicalSnapshotService(data);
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
async Task Reject(Func<Task> action, string name)
{
    try
    {
        await action();
    }
    catch (StudioXException)
    {
        Verify(true, name);
        return;
    }
    throw new InvalidOperationException("Expected rejection: " + name);
}
const string source = "Core/Src/main.c";
const string config = "Test.ioc";
const string code = "int init = 1;\r\n/* USER CODE BEGIN 3 */\r\nrun();\r\n/* USER CODE END 3 */\r\nint end = 2;\r\n";
var root = Directory.CreateDirectory(Path.Combine(area, "中文 工程")).FullName;
string FileAt(string path) => PathBoundary.Resolve(root, path);
async Task Write(string path, string text, Encoding? encoding = null)
{
    var file = FileAt(path);
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    await File.WriteAllTextAsync(file, text, encoding ?? new UTF8Encoding(false, true));
}
var project = new ProjectManifest(1, "Test", "", "", "", "STM32F103C8T6", "", CubeMxImportService.ToolsetId,
    CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId, ProjectKind.CubeMx,
    new(config, "cmake/gcc-arm-none-eabi.cmake", "Debug"));
await JsonStore.WriteAsync(FileAt(".studiox/project.json"), project);
await Write(config, "Mcu.CPN=STM32F103C8T6");
await Write(source, code, Encoding.Unicode);
await Write("BSP/电机.h", "#pragma once\n");
await Write("CMakeLists.txt", "project(Test)\n");
await Write("flash.ld", "MEMORY {}\n");
await Write("Drivers/CMSIS/a.h", "SDK");
await Write(".build/CMakeLists.txt", "build");
await File.WriteAllBytesAsync(FileAt("legacy.c"), [0xff, 0x36, 0x89, 0x22]);
Verify(await service.CompareAsync(root) == null, "打开新工程不会产生恢复点");
var baseline = await service.CaptureAsync(root);
Verify(baseline.Files == 6 && baseline.Warnings.Count == 1 && baseline.Preserved == 1 && baseline.Changes.Count == 0,
    "快照含配置、脚本、链接文件、源码和不可解码字节，忽略 SDK 和构建物");
var index = Directory.EnumerateFiles(Path.Combine(data, "graphical-snapshots"), "*.json").Single();
var time = File.GetLastWriteTimeUtc(index);
Verify((await service.CaptureAsync(root, replaceId: baseline.Id)).Id == baseline.Id && File.GetLastWriteTimeUtc(index) == time,
    "空变更不重写原恢复点");
var changed = code.Replace("init = 1", "init = 8").Replace("run();", "poll();");
await Write(source, changed, Encoding.Unicode);
await Write(config, "Mcu.CPN=STM32F407ZGT6");
await Write("BSP/new.h", "void foo(void);");
File.Delete(FileAt("BSP/电机.h"));
var report = await new GraphicalSnapshotService(data).CaptureAsync(root);
Verify(report.Id == baseline.Id && report.Changes.Count == 4 && report.AtRisk == 1 && report.Changes[0].Regions.SequenceEqual(["3"]) &&
    (await service.ReadBaselineAsync(root, config)) == "Mcu.CPN=STM32F103C8T6", "重复启动保留磁盘快照，识别用户区与配置变化");
var added = await service.PreviewAsync(root, "BSP/new.h");
Verify(!added.CanRestore && added.Diff.Contains("foo"), "新增文件差异只读");
var region = await service.PreviewAsync(root, source, region: "3");
Verify(region.CanRestore && region.Diff.Contains("run();") && region.Diff.Contains("poll();"), "按区恢复差异可审阅");
const string receipt = ".build/studiox-build-receipt.json";
const string memory = ".build/studiox-memory.json";
await Write(receipt, "old");
await Write(memory, "old");
await service.RestoreAsync(root, region);
Verify(!File.Exists(FileAt(receipt)) && !File.Exists(FileAt(memory)), "恢复前撤销旧固件凭据和内存快照");
var regenerated = changed.Replace("poll();", "run();");
Verify(File.ReadAllText(FileAt(source)) == regenerated && File.ReadAllBytes(FileAt(source)) is [0xff, 0xfe, ..],
    "恢复保留 UTF-16、换行与其他生成内容");
await Reject(() => service.RestoreAsync(root, region), "旧预览不可重复提交");
var editedLater = await service.PreviewAsync(root, source, draft: code, draftBase: regenerated);
Verify(editedLater.Proposed == code && !editedLater.Conflict, "再生成后开始编辑，仍保留用户主动撤销的变化");
var merge = await service.PreviewAsync(root, source, draft: code.Replace("run();", "move();"));
Verify(merge.CanRestore && merge.Proposed == regenerated.Replace("run();", "move();"), "不重叠修改三方合并");
var conflict = await service.PreviewAsync(root, source, draft: code.Replace("init = 1", "init = 6"));
Verify(conflict.Conflict && !conflict.CanRestore, "同位置修改必须人工选择");
await Reject(() => service.RestoreAsync(root, conflict), "合并冲突不能写入");
await Write(source, regenerated + "/* USER CODE BEGIN 3 */\n/* USER CODE END 3 */\n");
await Reject(() => service.PreviewAsync(root, source, region: "3"), "重复标记不拼接");
await Reject(() => service.RestoreAsync(root, merge), "草稿预览后磁盘变化拒绝恢复");
await Write(source, "generated\n");
var lost = (await service.CompareAsync(root))!.Changes.Single(entry => entry.Path == source);
Verify(lost.AtRisk == 1 && lost.Regions.Count == 0, "丢失标记提示风险，不盲目插入");
await service.RestoreAsync(root, await service.PreviewAsync(root, source));
Verify(File.ReadAllText(FileAt(source)) == code, "整文件恢复原始内容及格式");
var deleted = await service.PreviewAsync(root, "BSP/电机.h");
await Write(receipt, "old");
await service.RestoreAsync(root, deleted);
Verify(File.ReadAllText(FileAt("BSP/电机.h")) == "#pragma once\n" && !File.Exists(FileAt(receipt)), "中文路径删除后恢复并撤销旧凭据");
await Write("legacy.c", "new");
await service.RestoreAsync(root, await service.PreviewAsync(root, "legacy.c"));
Verify(File.ReadAllBytes(FileAt("legacy.c")) is [0xff, 0x36, 0x89, 0x22], "未知编码按原始字节恢复");
await Reject(() => service.PreviewAsync(root, "../foreign.c"), "路径越界拒绝");
await Reject(() => service.PreviewAsync(root, ".studiox/project.json"), "禁止恢复工程元数据");
await Reject(() => service.CaptureAsync(root, replaceId: "expired"), "拒绝失效的替换确认");
var preview = await service.PreviewAsync(root, config);
var replacement = await service.CaptureAsync(root, replaceId: baseline.Id);
Verify(replacement.Id != baseline.Id && replacement.Changes.Count == 0, "显式换点后仅保留一次基线");
await Reject(() => service.RestoreAsync(root, preview), "旧恢复点不能写入");
await File.WriteAllBytesAsync(FileAt("oversize.c"), new byte[4 * 1024 * 1024 + 1]);
await Reject(() => service.CaptureAsync(root, replaceId: replacement.Id), "超过大小限制拒绝覆盖恢复点");
Verify(await service.ReadBaselineAsync(root, config) == "Mcu.CPN=STM32F407ZGT6", "超限后原快照完整");
await File.WriteAllTextAsync(index, File.ReadAllText(index).Replace("legacy.c", "legacx.c"));
await Reject(() => service.CompareAsync(root), "索引路径被篡改不能恢复");
foreach (var (adapter, device, begin, end) in new[]
{
    (GraphicalProjectAdapter.At32, "AT32F403AVGT7", "add user code begin private define", "add user code end private define"),
    (GraphicalProjectAdapter.Gd32, "GD32F303ZET6", "user code [local 0] begin", "user code [local 0] end"),
    (GraphicalProjectAdapter.Py32, "PY32F030F28P6TU", "USER CODE BEGIN 3", "USER CODE END 3")
})
{
    root = Directory.CreateDirectory(Path.Combine(area, adapter.DevicePrefix)).FullName;
    var file = "Test" + adapter.Extension;
    await JsonStore.WriteAsync(FileAt(".studiox/project.json"), project with
    {
        Kind = ProjectKind.Vendor,
        EntryFile = source,
        DeviceId = device,
        CubeMx = null,
        Vendor = new(file, adapter.Generator)
    });
    await Write(file, "fixture");
    var original = $"/* {begin} */\nold();\n/* {end} */\n";
    await Write(source, original);
    var first = await service.CaptureAsync(root);
    await Write(source, original.Replace("old();", "new();"));
    var edit = (await service.CompareAsync(root))!.Changes.Single();
    await service.RestoreAsync(root, await service.PreviewAsync(root, source, region: edit.Regions.Single()));
    Verify(first.Files == 2 && edit.AtRisk == 1 && File.ReadAllText(FileAt(source)) == original,
        adapter.Generator + " 合成工程配置及用户区恢复");
}
if (args.Length == 2)
{
    // 所有写入仅用于构造独立样本仓库，不操作产品仓库或用户身份。
    var repository = Directory.CreateDirectory(Path.Combine(area, "仓库")).FullName;
    root = Directory.CreateDirectory(Path.Combine(repository, "下级 工程")).FullName;
    var git = new GitRepositoryService(args[1]);
    var gitData = Path.Combine(area, "git-data");
    var snapshots = new GraphicalSnapshotService(gitData, git);
    await git.InitializeAsync(repository);
    await JsonStore.WriteAsync(FileAt(".studiox/project.json"), project);
    await Write(config, "Mcu.CPN=STM32F103C8T6");
    await Write(source, code);
    var initial = await snapshots.CaptureAsync(root);
    Verify(initial.Git is { Branch: "main", Head: null, Prefix: "下级 工程" } && initial.GitChanged == false &&
        !Directory.Exists(FileAt(".git")), "父仓库空分支可快照，未创建嵌套仓库");
    var tracked = "下级 工程/" + source;
    await git.SetLocalIdentityAsync(repository, "Local Fixture", "test@example.invalid");
    await git.StageAsync(repository, [tracked]);
    await git.CommitAsync(repository, "local fixture");
    var firstHead = (await git.GetSnapshotAsync(repository)).HeadCommit!;
    Verify((await snapshots.ReviewAsync(root)) is { GitChanged: true, CurrentGit.Head: var actual } && actual == firstHead,
        "同分支新提交触发核对提醒");
    await Write(source, "staged\n");
    await git.StageAsync(repository, [tracked]);
    await Write(source, "unstaged\n");
    string[] RepositoryState() => Directory.GetFiles(Path.Combine(repository, ".git"), "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(file => file + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))).ToArray();
    var before = RepositoryState();
    var updated = await snapshots.CaptureAsync(root, replaceId: initial.Id);
    var background = await snapshots.CompareAsync(root);
    Verify(updated.Git?.Head == firstHead && background is { CurrentGit: null, GitChanged: null } &&
        background.Git == updated.Git && before.SequenceEqual(RepositoryState()) && File.ReadAllText(FileAt(source)) == "unstaged\n",
        "快照保持索引、引用、对象和工作区不变，后台比对只用本地基线");
    await Write(source, "local change\n");
    var priorReview = await snapshots.ReviewAsync(root);
    var priorPreview = await snapshots.PreviewAsync(root, source, review: priorReview);
    await git.CreateBranchAsync(repository, "test/分支", checkout: true);
    Verify((await snapshots.ReviewAsync(root)) is { GitChanged: true, CurrentGit.Branch: "test/分支" },
        "同提交切换分支也提醒");
    await Reject(() => snapshots.PreviewAsync(root, source, review: priorReview), "切换分支后不能沿用旧列表预览");
    await Reject(() => snapshots.RestoreAsync(root, priorPreview), "切换分支后不能写回旧预览");
    Verify(priorPreview.CanRestore && File.ReadAllText(FileAt(source)) == "local change\n", "换分支时保留磁盘文件");
    await snapshots.RestoreAsync(root, await snapshots.PreviewAsync(root, source, review: await snapshots.ReviewAsync(root)));
    Verify(File.ReadAllText(FileAt(source)) == "unstaged\n", "核对当前分支后可重新预览恢复");
    var detached = await new ProcessRunner().RunAsync(new(git.Executable, ["switch", "--detach", "HEAD"],
        repository, TimeSpan.FromSeconds(20), git.Environment()));
    Verify(detached.Success && (await snapshots.ReviewAsync(root)) is { GitChanged: true, CurrentGit.Branch: null, CurrentGit.Head: var detachedHead } &&
        detachedHead == firstHead, "识别分离 HEAD");
    var missing = new GraphicalSnapshotService(gitData, new GitRepositoryService(Path.Combine(area, "no-git")));
    await Write(source, "test\n");
    var fallback = await missing.CaptureAsync(root, replaceId: updated.Id);
    Verify(fallback.Git == null && fallback.GitWarning != null && await missing.ReadBaselineAsync(root, source) == "test\n",
        "Git 缺失保留原因并写入本地恢复点");
    var gitIndex = Directory.EnumerateFiles(Path.Combine(gitData, "graphical-snapshots"), "*.json").Single();
    var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(gitIndex))!;
    legacy["image"]!.AsObject().Remove("git");
    await File.WriteAllTextAsync(gitIndex, legacy.ToJsonString());
    Verify((await snapshots.CompareAsync(root))?.Id == fallback.Id, "兼容旧版无 Git 基线的快照");
    var rebound = await snapshots.CaptureAsync(root, replaceId: fallback.Id);
    Verify(rebound.Git?.Head == firstHead && rebound.Id != fallback.Id, "显式更新相同文件时可绑定当前基线");
    await File.WriteAllTextAsync(gitIndex, File.ReadAllText(gitIndex).Replace(firstHead, new string('0', firstHead.Length)));
    await Reject(() => snapshots.CompareAsync(root), "Git 提交身份受快照摘要保护");
}
Console.WriteLine($"PASS {checks} checks, offline only");
