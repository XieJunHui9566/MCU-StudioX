namespace StudioX.Application;

public sealed record GraphicalProjectInfo(string Generator, string ConfigurationFile, string DeviceId, string BuildFormat,
    bool Build, bool Download, bool Debug, bool ManagedSources, bool TargetCurrent = true);
