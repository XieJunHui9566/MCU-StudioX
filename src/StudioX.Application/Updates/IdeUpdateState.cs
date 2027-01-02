namespace StudioX.Application.Updates;

public sealed record IdeUpdateState(string Version, long Revision, bool AutoCheck, bool AutoDownload,
    DateTimeOffset? LastChecked, string Message, string? LastResult, IdeUpdateOffer? Offer, bool Ready);
