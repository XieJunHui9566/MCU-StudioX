namespace StudioX.Engine;

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using static Ag32SoftIpDesign;

/// <summary>工程始终保存完整快照。个人库只在显式收录和切换时读写，不参与重开和构建。</summary>
public sealed class Ag32IpVersions(string dataDirectory)
{
    private readonly string root = Path.Combine(Path.GetFullPath(dataDirectory), "soft-ip", "versions");

    private static void Check(Ag32IpPackage package)
    {
        if (package.Layout is not { FormatVersion: 3, Binding: null } layout)
        {
            throw Error("版本管理只支持格式 3 开放包。");
        }
        Ag32IpAuthoring.CheckIdentity(layout.Id, layout.Version);
        package.Validate();
    }

    private static string Digest(Ag32IpPackage package)
    {
        // 清单按属性顺序规范化，文件内容用长度分隔，避免不同文件边界产生相同摘要输入。
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var text in new[] { Ag32IpAuthoring.Manifest(package.Layout!), package.Verilog, package.Driver ?? "", package.Bench! })

        {
            hash.AppendData(Encoding.UTF8.GetBytes($"{text.Length}:{text}"));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string Fingerprint(Ag32IpPackage package)
    {
        Check(package);
        return Digest(package);
    }

    private static void CheckFolder(string folder)
    {
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)

        {
            throw Error($"IP 库不支持链接目录。{folder}");
        }
    }

    public (string Id, string Version)[] List()
    {
        if (!Directory.Exists(root))
        {
            return [];
        }
        CheckFolder(Path.GetDirectoryName(root)!);
        CheckFolder(root);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        return [.. from folder in Directory.EnumerateDirectories(root, "*", options)
                   from path in Directory.EnumerateDirectories(folder, "*", options)
                   let id = Path.GetFileName(folder)
                   let version = Path.GetFileName(path)
                   where Version.TryParse(version, out _) && File.Exists(Path.Combine(path, "ip.json"))
                   orderby id, Version.Parse(version) descending
                   select (id, version)];
    }

    public async Task<Ag32IpPackage> ReadAsync(string id, string version, CancellationToken token = default)
    {
        Ag32IpAuthoring.CheckIdentity(id, version);
        CheckFolder(Path.GetDirectoryName(root)!);
        CheckFolder(root);
        CheckFolder(Path.Combine(root, id));
        var path = Path.Combine(root, id, version);
        var package = await Ag32IpPackage.ImportAsync(Path.Combine(path, "ip.json"), token);
        Check(package);
        var stamp = new FileInfo(Path.Combine(path, "sha256.txt"));
        if (package.Descriptor.Id != id || package.Descriptor.Version != version ||
            !stamp.Exists || stamp.Length != 64 || stamp.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            await File.ReadAllTextAsync(stamp.FullName, token) != Digest(package))

        {
            throw Error($"个人库中的 {id} {version} 已被改动或不完整，请核对原始包。");
        }
        return package;
    }

    public async Task StoreAsync(Ag32IpPackage package, CancellationToken token = default)
    {
        Check(package);
        var d = package.Descriptor;
        var parent = Path.GetDirectoryName(root)!;
        Directory.CreateDirectory(parent);
        CheckFolder(parent);
        Directory.CreateDirectory(root);
        CheckFolder(root);
        var group = Path.Combine(root, d.Id);
        Directory.CreateDirectory(group);
        CheckFolder(group);
        var target = Path.Combine(group, d.Version);
        if (!Directory.Exists(target))
        {
            try
            {
                await PublishAsync(package, group, d.Version, true, token);
            }
            catch (IOException) when (Directory.Exists(target))
            { /* 并发收录在下方逐项核对。 */
            }
        }
        if (await ReadAsync(d.Id, d.Version, token) != package)

        {
            throw Error($"{d.Id} {d.Version} 已有不同内容，请修改版本号。个人库未覆盖。");
        }
    }

    public static Task<string> ExportAsync(Ag32IpPackage package, string parent, CancellationToken token = default)
    {
        Check(package);
        return PublishAsync(package, Path.GetFullPath(parent), package.Descriptor.Id, false, token);
    }

    private static async Task<string> PublishAsync(Ag32IpPackage package, string parent, string name, bool archive, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckFolder(parent);
        var target = Path.Combine(parent, name);
        if (Directory.Exists(target) || File.Exists(target))
        {
            throw Error($"目标已存在，请选择其他目录。{target}");
        }
        var stage = Path.Combine(parent, ".sx-ip-" + Guid.NewGuid().ToString("N"));
        var files = new Dictionary<string, string>
        {
            ["ip.json"] = Ag32IpAuthoring.Manifest(package.Layout!),
            ["core.v"] = package.Verilog,
            ["tb.v"] = package.Bench!
        };
        if (package.Driver != null)
        {
            files.Add("driver.h.in", package.Driver);
        }
        if (archive)
        {
            files.Add("sha256.txt", Digest(package));
        }
        Directory.CreateDirectory(stage);
        try
        {
            foreach (var (file, contents) in files)

            {
                await File.WriteAllTextAsync(Path.Combine(stage, file), contents, token);
            }
            if (await Ag32IpPackage.ImportAsync(Path.Combine(stage, "ip.json"), token) != package)

            {
                throw Error("导出内容与原包不同，已取消。");
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, target);
            return Path.Combine(target, "ip.json");
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                CheckFolder(stage);
                foreach (var file in files.Keys)
                {
                    File.Delete(Path.Combine(stage, file));
                }
                Directory.Delete(stage);
            }
        }
    }

    // 按名称迁移，不把清单顺序当作端口身份。任何实例不兼容都会在替换草稿前失败。
    public static Ag32SoftIp[] Switch(Ag32SoftIp[] design, Ag32IpPackage candidate)
    {
        Check(candidate);
        var next = candidate.Layout!;
        var copy = design.ToArray();
        var changed = false;
        for (int i = 0; i < copy.Length; i++)
        {
            var ip = copy[i];
            if (ip.Package?.Descriptor.Id != next.Id)
            {
                continue;
            }
            Check(ip.Package);
            var old = ip.Package.Layout!;
            var config = ip.Settings ?? throw Error($"{ip.Name} 无实例配置。");
            config.Validate(old);
            if (old.Version == next.Version && ip.Package != candidate)

            {
                throw Error($"{next.Id} {next.Version} 同版本内容冲突，请使用新版本号。");
            }
            if (old.WindowBytes != next.WindowBytes)
            {
                throw Error($"{ip.Name} 的 AHB 窗口大小发生变化。");
            }
            ImmutableArray<T> Map<TItem, T>(ImmutableArray<TItem> from, ImmutableArray<TItem> to,
                Func<TItem, string> key, ImmutableArray<T> values, string kind, bool compare = true)
            {
                if (from.Length != to.Length)
                {
                    throw Error($"{ip.Name} 的{kind}数量变化。");
                }
                var indices = from.Select((item, index) => (key: key(item), index)).ToDictionary(t => t.key, t => t.index);
                return [.. to.Select(item => indices.TryGetValue(key(item), out var j) &&
                    (!compare || EqualityComparer<TItem>.Default.Equals(from[j], item)) ? values[j] :
                    throw Error($"{ip.Name} 的{kind} {key(item)} 不兼容，请手动迁移。"))];
            }
            var updated = config with
            {
                Values = Map(old.Parameters, next.Parameters, p => p.Name, config.Values, "参数", false),
                Sources = Map(old.Inputs, next.Inputs, p => p.Name, config.Sources, "输入端口"),
                Targets = Map(old.Outputs, next.Outputs, p => p.Name, config.Targets, "输出端口"),
                Words = Map(old.Registers, next.Registers, r => r.Name, config.Words, "寄存器")
            };
            updated.Validate(next);
            copy[i] = ip with
            {
                Package = candidate,
                Settings = updated
            };
            changed = true;
        }
        if (!changed)
        {
            throw Error($"设计中没有 {next.Id} 实例。");
        }
        Validate(copy);
        return copy;
    }
}
