namespace StudioX.Updater;

using System.Text;
using static UpdateFiles;

internal sealed partial class ReleaseBaseline
{
    internal string ProductVersion => Version;
    internal long LocalRevision => NextRevision - 1;
    internal long OnlineRevision => release["onlineRevision"]?.GetValue<long>() ?? 0;
    internal string Channel => release["channel"]?.GetValue<string>() ?? "";
    internal string CoreHash => CoreFingerprint([]);

    // 只比较三个自包含宿主。工具清单、个人快照和本机修订从不参与在线匹配，也不打进在线包。
    private string CoreFingerprint(UpdateFile[] files)
    {
        var byName = files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var data = new StringBuilder("MCU-StudioX/core/v1\n");
        foreach (string name in Manifest.Paths.Order(StringComparer.Ordinal))
        {
            if (name == Release || name.StartsWith("docs/", StringComparison.Ordinal))
            {
                continue;
            }
            var hash = byName.TryGetValue(name, out var entry) ? entry.After : Manifest.Digest(name);
            data.Append(hash).Append(' ').Append(name).Append('\n');
        }
        return Hash(Encoding.UTF8.GetBytes(data.ToString()));
    }

    internal UpdatePayload CreateDistribution(string published, string commit, long revision, string[]? modules = null)
    {
        if (Channel != "preview" || revision <= OnlineRevision || revision <= 0)

        {
            throw new InvalidDataException("在线修订号或发布通道无效。");
        }
        var candidate = Create(published, null, commit, false) ?? throw new InvalidDataException("核心程序没有变化。");
        _ = Validate(candidate);
        var files = candidate.Plan.Files.Where(f => f.Path != Release).ToArray();
        if (modules != null)
        {
            // 按程序集选择，不能只更新其中一个宿主。未选中的模块沿用基线摘要和本机已有内容。
            var selected = modules.ToHashSet(StringComparer.Ordinal);
            if (selected.Count == 0 || selected.Count != modules.Length ||
                selected.Any(name => !files.Any(f => Path.GetFileName(f.Path) == name)))

            {
                throw new InvalidDataException("指定的模块重复、无变化或不在允许变更的程序集中。");
            }
            files = files.Where(f => selected.Contains(Path.GetFileName(f.Path))).ToArray();
        }
        var plan = new UpdatePlan(2, CoreHash, CoreFingerprint(files), Version, "core", false, revision, files, commit);
        return new(plan, files.Select(f => f.After).Distinct().ToDictionary(h => h, h => candidate.Blobs[h]));
    }

    // 下载完成和退出桌面后都要独立验签，再由本机旧清单推导完整新清单。禁止远端提供本机 release.json。
    internal UpdatePayload Localize(UpdatePayload distribution)
    {
        var plan = distribution.Plan;
        if (plan.Format != 2 || plan.Profile != "core" || plan.Personal || plan.Version != Version ||
            Channel != "preview" || plan.Revision <= OnlineRevision || plan.BaseHash != CoreHash ||
            plan.Files.Length == 0 || plan.Files.Any(f => !CanReplace(f.Path) || !f.Path.EndsWith(".dll", StringComparison.Ordinal)) ||
            CoreFingerprint(plan.Files) != plan.TargetHash)

        {
            throw new InvalidDataException("在线补丁与本机程序不匹配或包含受保护文件。");
        }
        var metadata = NextRelease(plan.SourceCommit!, false, plan.Revision);
        var hash = Hash(metadata);
        UpdateFile[] files = [.. plan.Files, new(Release, Manifest.Digest(Release), hash)];
        var local = new UpdatePlan(1, Manifest.Fingerprint, Hash(Manifest.Patch(files)), Version, Profile, Personal,
            NextRevision, files, OnlineRevision: plan.Revision);
        var result = new UpdatePayload(local, new Dictionary<string, byte[]>(distribution.Blobs) { [hash] = metadata });
        _ = Validate(result);
        return result;
    }
}
