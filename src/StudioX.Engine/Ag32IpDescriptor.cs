namespace StudioX.Engine;

public sealed record Ag32IpDescriptor(int FormatVersion, string Id, string Version, string Title,
    string Parameter, int Minimum, int Maximum, int DefaultValue, Ag32AhbAccess? Access);
