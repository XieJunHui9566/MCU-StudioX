namespace StudioX.Updater;

using static UpdateFiles;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is not ("create" or "create-online" or "inspect-online" or "apply" or "recover"))

            {
                throw new ArgumentException("使用 create、create-online、inspect-online、apply 或 recover，并以 --install 指定现有安装。");
            }
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 1; i < args.Length; i++)
            {
                var name = args[i];
                if (!name.StartsWith("--", StringComparison.Ordinal))
                {
                    throw new ArgumentException($"无效参数。{name}");
                }
                if (name != "--dirty" && i + 1 == args.Length)
                {
                    throw new ArgumentException($"缺少参数值。{name}");
                }
                options.Add(name, name == "--dirty" ? "true" : args[++i]);
            }
            string Take(string name) => options.Remove(name, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value : throw new ArgumentException($"缺少参数。{name}");
            void Done()
            {
                if (options.Count > 0)
                {
                    throw new ArgumentException($"不适用的参数。{options.Keys.First()}");
                }
            }
            var root = Root(Take("--install"));
            if (Path.Exists(At(root, ".studiox/project.json")))
            {
                throw new IOException("不能在工程目录更新。");
            }
            var transaction = new UpdateTransaction(StartupProbe.Run);
            switch (args[0])
            {
                case "inspect-online":
                    var archive = Path.GetFullPath(Take("--package"));
                    Done();
                    archive = At(Root(Path.GetDirectoryName(archive)!), Path.GetFileName(archive));
                    using (var stream = File.OpenRead(archive))
                    {
                        if (stream.Length is < 22 or > 130 * 1024 * 1024)

                        {
                            throw new InvalidDataException("待签发的在线补丁长度异常。");
                        }
                        var sha256 = HashFile(archive);
                        var content = UpdatePackage.ReadDistribution(archive, sha256);
                        DistributionAudit.Verify(root, stream, content);
                        _ = new ReleaseBaseline(root).Localize(content);
                        var delta = content.Plan;
                        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
                        {
                            version = delta.Version,
                            platform = "win-x64",
                            revision = delta.Revision,
                            baseHash = delta.BaseHash,
                            targetHash = delta.TargetHash,
                            sha256,
                            size = stream.Length,
                            sourceCommit = delta.SourceCommit
                        }));
                    }
                    break;
                case "create-online":
                    var onlinePublished = Root(Take("--publish"));
                    var onlinePath = Path.GetFullPath(Take("--output"));
                    var commit = Take("--source");
                    var revision = long.Parse(Take("--revision"), System.Globalization.CultureInfo.InvariantCulture);
                    string[]? modules = options.Remove("--modules", out var selection) ? selection.Split(',') : null;
                    Done();
                    var destination = Root(Path.GetDirectoryName(onlinePath)!);
                    if ((destination + "\\").StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ||
                        Path.Exists(At(destination, ".studiox/project.json")) || Path.Exists(onlinePath))

                    {
                        throw new IOException("请使用独立的在线补丁目录。");
                    }
                    var portable = new ReleaseBaseline(root).CreateDistribution(onlinePublished, commit, revision, modules);
                    UpdatePackage.WriteDistribution(onlinePath, portable);
                    Console.WriteLine($"在线核心补丁已生成，发布前须签发对应目录。{HashFile(onlinePath)}");
                    break;
                case "create":
                    var published = Root(Take("--publish"));
                    var docs = options.Remove("--docs", out var directory) ? Root(directory) : null;
                    var output = Path.GetFullPath(Take("--output"));
                    var source = Take("--source");
                    var dirty = options.Remove("--dirty");
                    Done();
                    var parent = Root(Path.GetDirectoryName(output)!);
                    if ((parent + "\\").StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ||
                        Path.Exists(At(parent, ".studiox/project.json")) || Path.Exists(output))

                    {
                        throw new IOException("请使用安装目录和工程目录以外的新补丁文件。");
                    }
                    if (Path.Exists(At(root, Pending)))
                    {
                        throw new IOException("请先恢复上次更新。");
                    }
                    var baseline = new ReleaseBaseline(root);
                    var payload = baseline.Create(published, docs, source, dirty);
                    if (payload == null)
                    {
                        Console.WriteLine("没有需要更新的文件。");
                        break;
                    }
                    _ = baseline.Validate(payload);
                    UpdatePackage.Write(output, payload);
                    var plan = UpdatePackage.Read(output).Plan;
                    Console.WriteLine($"本机修订 {plan.Revision}，{plan.Files.Length} 项，压缩后 {new FileInfo(output).Length:N0} 字节。");
                    foreach (var file in plan.Files)
                    {
                        Console.WriteLine("  " + file.Path);
                    }
                    break;
                case "apply":
                    IUpdateSource local = new LocalUpdateSource(Take("--package"));
                    Done();
                    await transaction.ApplyAsync(root, local);
                    break;
                case "recover":
                    Done();
                    transaction.Recover(root);
                    break;
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
