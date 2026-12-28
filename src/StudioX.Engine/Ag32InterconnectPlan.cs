namespace StudioX.Engine;

public sealed record Ag32InterconnectPlan(Ag32InterconnectLink[] Links, IReadOnlyDictionary<string, string> Occupied,
    Ag32InternalWire[] Manual, string[] SystemPorts, string[] BoundPorts, bool CanDeclare)
{
    public Ag32SoftIp[] Ips { get; init; } = [];
    public bool NeedsIpRefresh
    {
        get; init;
    }
    public bool UnsafePwm
    {
        get; init;
    }
    public string[] ReservedUnits { get; init; } = [];
}
