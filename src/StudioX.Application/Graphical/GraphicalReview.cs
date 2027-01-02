namespace StudioX.Application;

public sealed record GraphicalReview(GraphicalProjectInfo Project, GraphicalSnapshotReport? Snapshot, GraphicalHardwareReport Hardware, string? SnapshotError = null);
