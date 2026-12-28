namespace StudioX.Engine;

public sealed record Ag32IpEstimate(long Lut, long M9k, int Unknown)
{
    public const int LutBudget = 2048, M9kBudget = 4;
    public bool Over => Lut > LutBudget || M9k > M9kBudget;
    public bool Close => Unknown > 0 || Lut * 5 >= LutBudget * 4 || M9k == M9kBudget;
}
