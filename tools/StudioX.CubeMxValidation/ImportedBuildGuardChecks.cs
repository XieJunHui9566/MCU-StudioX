using System.Security.Cryptography;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

internal static class ImportedBuildGuardChecks
{
    // 在独立的最小工程中模拟准备后的变化。只调用启动前复核，不启动 OpenOCD。
    internal static async Task VerifyAsync(string fixture, ProjectManifest project, string generated)
    {
        using var copy = new ToolWorkspace();
        using var staged = new ToolWorkspace();
        var root = copy.DirectoryPath;
        await ProjectSourceSnapshot.CopyAsync(fixture, root, default);
        var manifest = Path.Combine(root, ".studiox/project.json");
        var toolLock = Path.Combine(root, ".studiox/toolchain.lock.json");
        var receiptFile = Path.Combine(root, BuildReceipt.RelativePath);
        var tools = new ToolchainLock(1, project.ToolsetId, project.ToolsetVersion, "fixture");
        await JsonStore.WriteAsync(manifest, project);
        await JsonStore.WriteAsync(toolLock, tools);
        var stamp = await DebugSourceStamp.ComputeAsync(root, default);
        const string path = ".build/firmware.elf";
        var published = Path.Combine(root, path);
        var snapshot = Path.Combine(root, ".build/session/debug.elf");
        var active = Path.Combine(staged.DirectoryPath, "debug.elf");
        Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
        byte[] contents = [1, 2, 3];
        var sha = Convert.ToHexString(SHA256.HashData(contents));
        var image = new BuiltImage(path, "elf", sha, path, sha);
        var receipt = new BuildReceipt(project, tools.Fingerprint, [image], stamp);
        await JsonStore.WriteAsync(receiptFile, receipt);
        foreach (var file in new[] { published, snapshot, active })
        {
            await File.WriteAllBytesAsync(file, contents);
        }
        var guard = new ImportedBuildGuard(project, stamp, tools, image, contents.Length);
        using (await guard.AcquireAsync(root, snapshot, null, default))
        {
        }
        using (await guard.AcquireAsync(root, snapshot, staged, default))
        {
        }

        // 保留旧时间戳和文件长度。仅凭元数据无法发现生成器替换了构建清单。
        var descriptor = Path.Combine(root, generated);
        var before = await File.ReadAllBytesAsync(descriptor);
        var when = File.GetLastWriteTimeUtc(descriptor);
        var changed = before.ToArray();
        changed[^1] ^= 1;
        await File.WriteAllBytesAsync(descriptor, changed);
        File.SetLastWriteTimeUtc(descriptor, when);
        await RejectAsync("regenerated source list");
        await File.WriteAllBytesAsync(descriptor, before);
        await File.WriteAllBytesAsync(published, [3, 2, 1]);
        await RejectAsync("published ELF");
        await File.WriteAllBytesAsync(published, contents);
        await File.WriteAllBytesAsync(active, [1, 3, 2]);
        await RejectAsync("private ELF");
        await File.WriteAllBytesAsync(active, contents);
        await JsonStore.WriteAsync(toolLock, tools with
        {
            Fingerprint = "different"
        });
        await RejectAsync("toolchain lock");
        await JsonStore.WriteAsync(toolLock, tools);
        await JsonStore.WriteAsync(receiptFile, receipt with
        {
            Images = [image with { RelativePath = ".build/other.elf" }]
        });
        await RejectAsync("different receipt");
        File.Delete(receiptFile);
        await RejectAsync("withdrawn receipt");
        await JsonStore.WriteAsync(receiptFile, receipt);
        using (await guard.AcquireAsync(root, snapshot, staged, default))
        {
        }
        Console.WriteLine($"PASS {project.Kind} pre-launch guard, regeneration, tool lock, published/staged ELF and receipt changes");

        async Task RejectAsync(string reason)
        {
            try
            {
                using var unexpected = await guard.AcquireAsync(root, snapshot, staged, default);
            }
            catch (StudioXException error) when (error.Code == "IMPORTED_BUILD_STALE")
            {
                return;
            }
            throw new InvalidOperationException("Missed stale imported project: " + reason);
        }
    }
}
