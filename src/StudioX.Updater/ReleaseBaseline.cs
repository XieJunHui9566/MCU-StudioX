namespace StudioX.Updater;

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using static UpdateFiles;

internal sealed partial class ReleaseBaseline
{
    internal ReleaseIndex Manifest
    {
        get;
    }
    private readonly JsonObject release;
    private readonly string root;
    private string Version => release["version"]!.GetValue<string>();
    private string Profile => release["distributionProfile"]!.GetValue<string>();
    private bool Personal => release["localPersonalSnapshot"]?.GetValue<bool>() ?? false;
    private long NextRevision => checked((release["localRevision"]?.GetValue<long>() ?? 0) + 1);

    internal ReleaseBaseline(string root)
    {
        this.root = root;
        Manifest = new ReleaseIndex(Read(At(root, UpdateFiles.Index), MaxIndex));
        var bytes = Read(At(root, Release), 1024 * 1024);
        if (Hash(bytes) != Manifest.Digest(Release))
        {
            throw new InvalidDataException("本机发行信息已改变。");
        }
        release = JsonNode.Parse(bytes)!.AsObject();
        if (release["product"]?.GetValue<string>() != "MCU StudioX" || release["formatVersion"]?.GetValue<int>() != 1 ||
            release["platform"]?.GetValue<string>() != "win-x64" || Profile is not ("full" or "light") ||
            Personal && Profile != "full" || NextRevision < 1 ||
            FileVersionInfo.GetVersionInfo(At(root, "MCU StudioX.dll")).ProductVersion != Version)

        {
            throw new InvalidDataException("不支持此安装或产品版本不一致。");
        }

        foreach (var (prefix, entry) in Hosts)
        {
            var config = prefix + entry + ".runtimeconfig.json";
            foreach (string name in new[] { config, prefix + entry + ".exe", prefix + entry + ".dll",
                prefix + entry + ".deps.json", prefix + "coreclr.dll", prefix + "hostfxr.dll", prefix + "hostpolicy.dll" })

            {
                RequireHash(At(root, name), Manifest.Digest(name));
            }
            var runtime = JsonNode.Parse(Read(At(root, config), 1024 * 1024))!["runtimeOptions"]!;
            if (runtime["includedFrameworks"] is not JsonArray { Count: > 0 } || runtime["framework"] != null ||
                runtime["frameworks"] != null)

            {
                throw new InvalidDataException($"必须使用自包含发布。{config}");
            }
        }
    }

    private byte[] NextRelease(string source, bool dirty, long? onlineRevision = null)
    {
        if (source.Length != 40 || !source.All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException("无效的源码提交号。");
        }
        var next = release.DeepClone().AsObject();
        next["localRevision"] = NextRevision;
        next["sourceCommit"] = source;
        next["sourceDirty"] = dirty;
        next["updateMode"] = onlineRevision.HasValue ? "online-incremental" : "local-incremental";
        if (onlineRevision is { } revision)
        {
            if (dirty || revision <= OnlineRevision)
            {
                throw new InvalidDataException("在线修订必须来自干净的发行源码且高于已安装修订。");
            }
            next["onlineRevision"] = revision;
        }
        return JsonSerializer.SerializeToUtf8Bytes(next, new JsonSerializerOptions { WriteIndented = true });
    }

    internal UpdatePayload? Create(string published, string? docs, string source, bool dirty)
    {
        if (FileVersionInfo.GetVersionInfo(At(published, "MCU StudioX.dll")).ProductVersion != Version)

        {
            throw new InvalidDataException("本机增量更新仅支持相同产品版本，请使用匹配的自包含发布。");
        }
        var files = new List<UpdateFile>();
        var blobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        void Include(string name, byte[] bytes)
        {
            var previous = Manifest.Digest(name);
            var next = Hash(bytes);
            if (next == previous)
            {
                return;
            }
            if (!CanReplace(name))
            {
                throw new InvalidDataException($"运行时或依赖已变化，请使用完整安装包。{name}");
            }
            files.Add(new(name, previous, next));
            blobs.TryAdd(next, bytes);
        }

        foreach (var (prefix, entry) in Hosts)
        {
            var dir = prefix == "" ? published : At(published, prefix.TrimEnd('/'));
            // 顶层宿主依赖必须与已装版本相同，防止漏掉新依赖或混用框架依赖入口。
            foreach (var path in Directory.EnumerateFiles(dir))
            {
                string name = prefix + Path.GetFileName(path);
                if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    && !name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
                    && !name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var input = At(published, name);
                if (!CanReplace(name))
                {
                    RequireHash(input, Manifest.Digest(name));
                }
                else
                {
                    Include(name, Read(input));
                }
            }
            foreach (var file in new[] { "coreclr.dll", "hostfxr.dll", "hostpolicy.dll", entry + ".exe", entry + ".runtimeconfig.json", entry + ".deps.json" })

            {
                if (!File.Exists(At(published, prefix + file)))
                {
                    throw new InvalidDataException($"发布缺少自包含文件。{prefix}{file}");
                }
            }
        }
        foreach (var name in Manifest.Paths.Where(n => CanReplace(n) && n.EndsWith(".dll", StringComparison.Ordinal)))
        {
            if (!File.Exists(At(published, name)))
            {
                throw new InvalidDataException($"发布缺少现有模块。{name}");
            }
            RequireHash(At(root, name), Manifest.Digest(name));
        }
        if (docs != null)
        {
            foreach (var doc in Documents)
            {
                string name = "docs/" + doc;
                if (Manifest.Paths.Contains(name) && File.Exists(At(docs, doc)))

                {
                    Include(name, Read(At(docs, doc)));
                }
            }
        }
        if (files.Count == 0)
        {
            return null;
        }
        Include(Release, NextRelease(source, dirty));
        var changes = files.OrderBy(f => f.Path == Release).ThenBy(f => f.Path, StringComparer.Ordinal).ToArray();
        var plan = new UpdatePlan(1, Manifest.Fingerprint, Hash(Manifest.Patch(changes)), Version, Profile, Personal, NextRevision, changes);
        foreach (var file in changes)
        {
            RequireHash(At(root, file.Path), file.Before);
        }
        return new UpdatePayload(plan, blobs);
    }

    internal byte[] Validate(UpdatePayload payload)
    {
        var plan = payload.Plan;
        if (plan.BaseHash != Manifest.Fingerprint || plan.Version != Version || plan.Profile != Profile ||
            plan.Personal != Personal || plan.Revision != NextRevision)

        {
            throw new InvalidDataException("当前安装与补丁的基线、发行类型或修订号不符，请重新生成补丁。");
        }
        var next = Manifest.Patch(plan.Files);
        if (Hash(next) != plan.TargetHash)
        {
            throw new InvalidDataException("目标发行清单摘要不匹配。");
        }
        var file = plan.Files.Single(f => f.Path == Release);
        var meta = JsonNode.Parse(payload.Blobs[file.After])!.AsObject();
        var expected = NextRelease(meta["sourceCommit"]!.GetValue<string>(), meta["sourceDirty"]!.GetValue<bool>(), plan.OnlineRevision);
        if (!JsonNode.DeepEquals(meta, JsonNode.Parse(expected)))

        {
            throw new InvalidDataException("补丁试图更改当前安装的组件或发行信息。");
        }
        var byName = plan.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var modules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Manifest.Paths.Where(n => CanReplace(n) && n.EndsWith(".dll", StringComparison.Ordinal)))
        {
            var hash = Manifest.Digest(path);
            RequireHash(At(root, path), hash);
            var final = byName.TryGetValue(path, out var update) ? update.After : hash;
            var name = Path.GetFileName(path);
            if (!modules.TryAdd(name, final) && modules[name] != final)

            {
                throw new InvalidDataException($"多个宿主的模块版本不一致。{name}");
            }
        }
        return next;
    }
}
