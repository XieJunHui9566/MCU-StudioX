namespace StudioX.Application;

public sealed record Ag32SignalLocation(string Path, int Line, string Code)
{
    public override string ToString() => $"{Path}  ·  第 {Line} 行    {Code.Trim()}";
}
