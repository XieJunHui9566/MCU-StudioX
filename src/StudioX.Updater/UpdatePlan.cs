namespace StudioX.Updater;

internal sealed record UpdateFile(string Path, string Before, string After);

internal sealed record UpdatePlan(int Format, string BaseHash, string TargetHash, string Version, string Profile,
    bool Personal, long Revision, UpdateFile[] Files, string? SourceCommit = null, long? OnlineRevision = null);

internal sealed record UpdatePayload(UpdatePlan Plan, IReadOnlyDictionary<string, byte[]> Blobs);
