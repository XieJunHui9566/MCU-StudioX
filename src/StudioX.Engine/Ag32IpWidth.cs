namespace StudioX.Engine;

using System.Text.Json.Serialization;

/// <summary>仅接受确定位宽或一个参数名，不在宿主执行表达式。</summary>
[JsonConverter(typeof(Ag32IpWidthConverter))]
public readonly record struct Ag32IpWidth(int Bits, string? Parameter = null)
{
    internal string Range => Parameter != null ? $"[{Parameter}-1:0]" : Bits == 1 ? "" : $"[{Bits - 1}:0]";
}
