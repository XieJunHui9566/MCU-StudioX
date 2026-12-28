namespace StudioX.Engine;

using System.Collections.Immutable;
using System.Text.Json.Serialization;
public sealed record Ag32IpRegister(string Name, Ag32IpWidth Width, Ag32AhbAccess Access)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Offset
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? Reset
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<Ag32IpField> Fields
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<Ag32IpField> WriteFields
    {
        get; init;
    }
    public bool Equals(Ag32IpRegister? other) => other != null && Name == other.Name && Width == other.Width &&
        Access == other.Access && Offset == other.Offset && Reset == other.Reset &&
        (Fields.IsDefault ? other.Fields.IsDefault : !other.Fields.IsDefault && Fields.SequenceEqual(other.Fields)) &&
        (WriteFields.IsDefault ? other.WriteFields.IsDefault : !other.WriteFields.IsDefault && WriteFields.SequenceEqual(other.WriteFields));
    public override int GetHashCode() => HashCode.Combine(Name, Width, Access, Offset, Reset);
}
