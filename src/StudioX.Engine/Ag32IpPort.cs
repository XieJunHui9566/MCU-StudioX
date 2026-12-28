namespace StudioX.Engine;

using System.Text.Json.Serialization;
public sealed record Ag32IpPort(string Name, Ag32IpWidth Width)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Interrupt
    {
        get; init;
    }
}
