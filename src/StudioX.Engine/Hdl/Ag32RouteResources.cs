namespace StudioX.Engine.Hdl;

public sealed record Ag32RouteResources(string Slices, int Lut, int Ff, int Sram, int Bram)
{
    public override string ToString() => $"片内逻辑资源 · 切片 {Slices} · LUT {Lut} · FF {Ff} · SRAM {Sram} · BRAM {Bram}";
}
