using System.Text.Json;
using StudioX.Application;
using StudioX.Application.Mcp;
using StudioX.Engine;
using StudioX.Engine.Arduino;
using StudioX.Packages;

internal static class BuildVerificationChecks
{
    internal static async Task ZephyrAsync(string runtime, string packs, string output, Action<bool, string> check)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("请提供新的隔离输出目录。");
        }
        var project = Path.Combine(Path.GetFullPath(output), "app");
        var selected = (await new PackRepository(packs).ListCatalogAsync()).Single(p =>
            p.Manifest.Id == "studiox.stm32f407" && p.Manifest.Version == "0.1.3");
        await new ZephyrProjectService().CreateFromPackAsync(selected, "STM32F407ZG", "zephyr_app", project);
        await using var services = new WorkbenchService(runtime, Path.Combine(output, "data"));
        var grants = new Authorizer { Allow = true };
        await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, project, grants,
            includePlugins: false));
        var raw = await session.CallToolAsync("project_verify", "{}");
        await File.WriteAllTextAsync(Path.Combine(output, "verify.json"), raw);
        var result = JsonSerializer.Deserialize<JsonElement>(raw);
        check(result.TryGetProperty("status", out var status) && status.GetString() == "passed" &&
            File.Exists(Path.Combine(project, ".build", "zephyr", "zephyr.elf")), "Zephyr 新工程的 ELF 和源码凭据可通过验证");
        var log = await session.CallToolAsync("project_build_log", "{}");
        check(JsonSerializer.Deserialize<JsonElement>(log).GetProperty("totalBytes").GetInt64() ==
            new FileInfo(Path.Combine(project, ".build/zephyr/build.log")).Length &&
            grants.Requests.All(r => r.Permission == StudioXMcpPermission.Build), "Zephyr 读取本次后端日志，仅需编译权限");
    }

    internal static async Task NativeAsync(WorkbenchService services, string project, string output, Action<bool, string> check)
    {
        var hex = Path.Combine(project, ".build", "firmware.hex");
        byte[]? before = null;
        var polls = 0;
        await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, project,
            new Authorizer { Allow = true }, async () =>
            {
                // 在真实编译完成、UI 返回最新编辑状态时模拟外部进程改写 HEX，保留其他全部产物。
                if (++polls == 3)
                {
                    before = await File.ReadAllBytesAsync(hex);
                    await File.WriteAllBytesAsync(hex, [.. before.SkipLast(1), (byte)(before[^1] ^ 1)]);
                }
                return false;
            }, includePlugins: false));
        try
        {
            var text = await session.CallToolAsync("project_verify", """{"simulate":true}""");
            await File.WriteAllTextAsync(Path.Combine(output, "stale-image.json"), text);
            using var result = JsonDocument.Parse(text);
            var root = result.RootElement;
            check(before != null && root.GetProperty("build").GetProperty("Success").GetBoolean() &&
                !root.GetProperty("Success").GetBoolean() && root.GetProperty("stale").GetBoolean() &&
                root.GetProperty("staleReason").GetString()!.Contains("firmware.hex") &&
                root.GetProperty("simulation").GetProperty("status").GetString() == "skipped",
                "SDCC 同长度 HEX 内容变化时拒绝原凭据并跳过仿真");
        }
        finally
        {
            if (before != null)
            {
                await File.WriteAllBytesAsync(hex, before);
            }
        }
    }

    internal static async Task ArduinoAsync(string runtime, string output, Action<bool, string> check)
    {
        const string name = "VerifyUno";
        var project = Path.Combine(output, name);
        await new ArduinoProjectService().CreateAsync(name, "uno", project);
        await using var services = new WorkbenchService(runtime, Path.Combine(output, "avr-data"));
        Directory.CreateDirectory(Path.Combine(project, ".build"));
        await File.WriteAllTextAsync(Path.Combine(project, ".build", "studiox-build.log"), "STALE_NATIVE_LOG");
        var polls = 0;
        var change = false;
        var removeLock = false;
        var lockPath = Path.Combine(project, ArduinoDependencyLock.RelativePath);
        await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, project,
            new Authorizer { Allow = true }, async () =>
            {
                if (change && ++polls == 3)
                {
                    if (removeLock)
                    {
                        File.Delete(lockPath);
                    }
                    else
                    {
                        await File.AppendAllTextAsync(Path.Combine(project, name + ".ino"), "\n// external source change\n");
                    }
                }
                return false;
            }, includePlugins: false));
        using var result = JsonDocument.Parse(await session.CallToolAsync("project_verify", "{}"));
        check(result.RootElement.GetProperty("Success").GetBoolean(), "Arduino Uno 编译后重新核对工具、源码、库及固件凭据");
        var log = result.RootElement.GetProperty("build").GetProperty("LogPath").GetString()!;
        using var page = JsonDocument.Parse(await session.CallToolAsync("project_build_log", "{}"));
        var text = page.RootElement.GetProperty("text").GetString()!;
        check(text.Length > 0 && !text.Contains("STALE_NATIVE_LOG") && (await File.ReadAllTextAsync(log)).StartsWith(text, StringComparison.Ordinal),
            "Arduino 日志只读本后端，忽略残余的原生构建日志");
        change = true;
        var stale = await session.CallToolAsync("project_verify", "{}");
        await File.WriteAllTextAsync(Path.Combine(output, "arduino-stale.json"), stale);
        using var changed = JsonDocument.Parse(stale);
        check(changed.RootElement.GetProperty("build").GetProperty("Success").GetBoolean() &&
            !changed.RootElement.GetProperty("Success").GetBoolean() && changed.RootElement.GetProperty("stale").GetBoolean(),
            "Arduino 源码在最后一次编辑快照时变化，旧产物不能通过验证");
        polls = 0;
        removeLock = true;
        using var unlocked = JsonDocument.Parse(await session.CallToolAsync("project_verify", "{}"));
        check(unlocked.RootElement.GetProperty("stale").GetBoolean() && !File.Exists(lockPath),
            "Arduino 依赖锁丢失后拒绝旧产物，验证过程不补写锁");
    }
}
