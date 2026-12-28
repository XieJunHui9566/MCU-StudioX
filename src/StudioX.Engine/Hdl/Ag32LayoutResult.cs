namespace StudioX.Engine.Hdl;

public sealed record Ag32LayoutResult(int Seed, bool Selected, decimal? SysMhz, decimal? SetupNs, decimal? HoldNs,
    int Covered, int Total, string Critical, Ag32RouteResources? Resources, string? Diagnostic)
{
    public bool Passed => Diagnostic == null && Total > 0 && Covered == Total && SetupNs >= 0 && HoldNs >= 0;
    public decimal? MarginNs => SetupNs is decimal setup && HoldNs is decimal hold ? Math.Min(setup, hold) : null;
}
