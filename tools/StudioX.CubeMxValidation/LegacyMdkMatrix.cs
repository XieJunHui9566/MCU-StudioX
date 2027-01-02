using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>按清单从独立副本调用 IDE 构建入口。逐目标保存原始日志，即使某个工程失败也不跳过其余目标。</summary>
internal static class LegacyMdkMatrix
{
    private sealed record Sample(string Id, string Root, string File);
    private sealed record Result(string Id, string File, string? Target, string? Device, string Phase,
        bool Success, long Milliseconds, string? InputHash, string? ElfSha256, long? BinaryBytes, string? Error,
        string? BinarySha256 = null, string? CMakeSha256 = null, int DetachedFiles = 0, string? DetachedHash = null);

    public static async Task<int> RunAsync(string runtime, string output, string input, int workers, bool detached = false)
    {
        output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        var samples = File.ReadLines(input).Where(line => !string.IsNullOrWhiteSpace(line)).Select(line =>
        {
            var fields = line.Split('\t');
            if (fields.Length != 3 || fields[0].Length is 0 or > 12 || !fields[0].All(char.IsAsciiDigit))

            {
                throw new InvalidDataException("Expected numeric id, source root and relative project path.");
            }
            var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fields[1]));
            if (!File.Exists(PathBoundary.Resolve(source, fields[2])) ||
                output.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))

            {
                throw new InvalidDataException("Missing project or overlapping output: " + fields[0]);
            }
            return new Sample(fields[0], source, fields[2]);
        }).ToArray();
        if (workers is < 1 or > 6 || samples.Length == 0 || Path.Exists(output) ||
            samples.Select(s => s.Id).Distinct().Count() != samples.Length)

        {
            throw new InvalidDataException("Use 1–6 workers, distinct IDs and a fresh output folder.");
        }

        var data = Directory.CreateDirectory(Path.Combine(output, "data")).FullName;
        if (detached)
        {
            await File.WriteAllTextAsync(Path.Combine(output, ".detached-matrix"), "StudioX detached test copies v1");
        }
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var inspector = new ProjectDirectoryInspector(new CubeMxImportService(catalog));
        var logDir = Directory.CreateDirectory(Path.Combine(output, "logs")).FullName;
        var failed = 0;
        var total = 0;
        var sync = new object();
        await Parallel.ForEachAsync(samples, new ParallelOptions { MaxDegreeOfParallelism = workers }, async (sample, token) =>
        {
            // 单个 IDE 会话拒绝并发构建。不同副本各持有独立会话，共享只读的组件校验缓存。
            var builds = new BuildService(catalog, userDataDirectory: data);
            var root = Path.Combine(output, "工程 " + sample.Id);
            var watch = Stopwatch.StartNew();
            var phase = "copy";
            var index = 0;
            string? hash = null;
            try
            {
                await ProjectSourceSnapshot.CopyAsync(sample.Root, root, token);
                hash = await ProjectSourceSnapshot.HashAsync(root, false, token);
                phase = "discover";
                var open = await inspector.InspectAsync(root, review: true, token: token);
                var targets = open.Mdk?.Where(t => t.File.Equals(sample.File, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (targets is not { Length: > 0 })
                {
                    throw new InvalidDataException("MDK target not discovered.");
                }
                foreach (var target in targets)
                {
                    var key = sample.Id + "-" + (++index);
                    var log = Path.Combine(logDir, key + ".log");
                    try
                    {
                        // 转换后根 CMakeLists.txt 归用户所有。不同 Target 不能再复用或覆盖同一份入口。
                        if (index > 1)
                        {
                            phase = "copy";
                            root = Path.Combine(output, "工程 " + key);
                            await ProjectSourceSnapshot.CopyAsync(sample.Root, root, token);
                        }
                        phase = "convert";
                        var preview = await LegacyMdkService.PreviewAsync(root, target, token);
                        var project = await VendorProjectService.ImportAsync(root, preview, token: token);
                        var cmake = Path.Combine(root, "CMakeLists.txt");
                        if (project.Vendor?.StandaloneCMake != true || project.Vendor.TargetName != target.Name)

                        {
                            throw new InvalidDataException("Expected a converted project for the selected target.");
                        }
                        var script = await File.ReadAllBytesAsync(cmake, token);
                        var expected = hash;
                        var removed = 0;
                        if (detached)
                        {
                            phase = "detach";
                            if (LegacyMdkChecks.OriginalInputs(root, token) != hash || Directory.Exists(Path.Combine(root, ".build")))

                            {
                                throw new InvalidDataException("Conversion changed original inputs or left a build cache.");
                            }
                            removed = Detach(output, root, key, target.File, token);
                            expected = LegacyMdkChecks.OriginalInputs(root, token);
                            phase = "reopen";
                            var reopened = await inspector.InspectAsync(root, review: true, token: token);
                            if (reopened.Existing != project || reopened.Mdk != null || reopened.Warning != null || reopened.Vendor != null)

                            {
                                throw new InvalidDataException("Reopening depends on the original project.");
                            }
                            project = reopened.Existing;
                        }
                        phase = "build";
                        var build = await builds.BuildAsync(root, cancellationToken: token);
                        await File.WriteAllTextAsync(log, build.Log, token);
                        if (!build.Success)
                        {
                            throw new InvalidDataException("See build log.");
                        }
                        phase = "verify";
                        await builds.RequireCurrentArtifactsAsync(root, project, build, token);
                        if (!script.AsSpan().SequenceEqual(File.ReadAllBytes(cmake)) ||
                            LegacyMdkChecks.OriginalInputs(root, token) != expected)

                        {
                            throw new InvalidDataException("Conversion or build changed project inputs.");
                        }
                        var dir = Path.Combine(root, ".build");
                        foreach (var ext in new[] { "elf", "bin", "hex", "map" })

                        {
                            if (new FileInfo(Path.Combine(dir, "firmware." + ext)) is not { Exists: true, Length: > 0 })

                            {
                                throw new InvalidDataException("Missing firmware." + ext);
                            }
                        }
                        var binary = await File.ReadAllBytesAsync(Path.Combine(dir, "firmware.bin"), token);
                        var layout = await VendorProjectService.ReadMemoryAsync(root, project, token);
                        var pc = BitConverter.ToUInt32(binary, 4);
                        if (BitConverter.ToUInt32(binary) != (ulong)layout.RamOrigin + layout.RamBytes ||
                            (pc & 1) == 0 || pc < layout.FlashOrigin || pc >= (ulong)layout.FlashOrigin + layout.FlashBytes ||
                            binary.Length > layout.FlashBytes)
                        {
                            throw new InvalidDataException("Invalid stack or reset vector.");
                        }
                        await using var elf = File.OpenRead(Path.Combine(dir, "firmware.elf"));
                        var digest = Convert.ToHexString(await SHA256.HashDataAsync(elf, token));
                        Record(new(key, sample.File, target.Name, project.DeviceId, phase, true, watch.ElapsedMilliseconds,
                            hash, digest, binary.LongLength, null, Convert.ToHexString(SHA256.HashData(binary)),
                            Convert.ToHexString(SHA256.HashData(script)), removed, detached ? expected : null));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        await File.AppendAllTextAsync(log, Environment.NewLine + ex, token);
                        Record(new(key, sample.File, target.Name, target.Device, phase, false, watch.ElapsedMilliseconds,
                            hash, null, null, ex.Message));
                    }
                    watch.Restart();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await File.WriteAllTextAsync(Path.Combine(logDir, sample.Id + "-0.log"), ex.ToString(), token);
                Record(new(sample.Id + "-0", sample.File, null, null, phase, false, watch.ElapsedMilliseconds,
                    hash, null, null, ex.Message));
            }
        });
        Console.WriteLine($"Projects {samples.Length}, results {total}, failures {failed}.");
        return failed == 0 ? 0 : 1;

        void Record(Result result)
        {
            lock (sync)
            {
                File.AppendAllText(Path.Combine(output, "results.jsonl"), JsonSerializer.Serialize(result) + "\n");
                total++;
                if (!result.Success)
                {
                    failed++;
                }
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} {total} {result.Id} {(result.Success ? "PASS" : "FAIL")} {result.Phase} {result.Milliseconds} ms");
            }
        }
    }

    // 只移动本次新建副本内的文件。目录内的真实 C 源码、头文件与静态库仍是 GCC 工程的输入。
    private static int Detach(string output, string root, string key, string descriptor, CancellationToken token)
    {
        if (Path.GetDirectoryName(root) != output || !Path.GetFileName(root).StartsWith("工程 ", StringComparison.Ordinal) ||
            !File.Exists(Path.Combine(output, ".detached-matrix")))
        {
            throw new InvalidDataException("Expected a new matrix copy.");
        }
        var removed = ProjectSourceSnapshot.Files(root, token: token).Where(KeilFile).ToArray();
        if (!removed.Contains(descriptor, StringComparer.OrdinalIgnoreCase))

        {
            throw new InvalidDataException("Selected descriptor not in the test copy.");
        }
        var archive = Directory.CreateDirectory(Path.Combine(output, "detached", key)).FullName;
        foreach (var relative in removed)
        {
            token.ThrowIfCancellationRequested();
            var path = PathBoundary.Resolve(archive, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Move(PathBoundary.Resolve(root, relative), path);
        }
        if (ProjectSourceSnapshot.Files(root, token: token).Any(KeilFile))

        {
            throw new InvalidDataException("Keil inputs remain in the test copy.");
        }
        File.WriteAllLines(Path.Combine(output, "logs", key + ".removed.txt"), removed);
        return removed.Length;

        static bool KeilFile(string path) => StandaloneCMakeInputs.Excludes(path) ||
            Path.GetExtension(path).ToLowerInvariant() is ".s" or ".asm" or ".axf" or ".o" or ".obj" or ".crf" or ".uvmpw" ||
            path.Split('/').Contains("Objects", StringComparer.OrdinalIgnoreCase) &&
                Path.GetExtension(path).ToLowerInvariant() is ".bin" or ".hex" or ".elf" or ".map" or ".d";
    }
}
