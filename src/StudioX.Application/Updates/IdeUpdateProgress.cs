namespace StudioX.Application.Updates;

public sealed record IdeUpdateProgress(string Message, long Received, long Total);
