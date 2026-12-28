namespace StudioX.Engine;

using System.Text.Json.Serialization;
public sealed record Ag32IpResources(int Lut, int M9k, string? Parameter, int LutPerUnit, int M9kPerUnit)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LutPerOwner
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Scale
    {
        get; init;
    }
}
