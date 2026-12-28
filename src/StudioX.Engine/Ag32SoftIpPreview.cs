namespace StudioX.Engine;

public sealed record Ag32SoftIpPreview(Ag32InterconnectLink[] Links, string Verilog, string Header, string Manifest)
{
    public Ag32VerilogPort[] Pads { get; init; } = [];
    public string Registers { get; init; } = "";
    public Ag32IpEstimate Estimate { get; init; } = new(0, 0, 0);
    public IReadOnlyDictionary<string, Ag32IpEstimate> InstanceEstimates { get; init; } = new Dictionary<string, Ag32IpEstimate>();
}
