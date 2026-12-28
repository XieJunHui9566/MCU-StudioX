namespace StudioX.Engine;

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using static Ag32SoftIpDesign;

public sealed record Ag32IpSettings(ImmutableArray<int> Values, ImmutableArray<string> Sources,
    ImmutableArray<string> Targets, ImmutableArray<int> Words)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WindowOffset
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Locked
    {
        get; init;
    }
    public bool Equals(Ag32IpSettings? other) => other != null && WindowOffset == other.WindowOffset && Locked == other.Locked && Values.SequenceEqual(other.Values) &&
        Sources.SequenceEqual(other.Sources) && Targets.SequenceEqual(other.Targets) && Words.SequenceEqual(other.Words);
    public override int GetHashCode() => HashCode.Combine(Values.Length, Sources.Length, Targets.Length, Words.Length);

    internal void Validate(Ag32IpLayout layout)
    {
        // 无总线的画布不会进入 ValidateWindows，工程快照也必须在这里检查。
        if (!layout.HasRegisterWindow && (WindowOffset != null || Locked))

        {
            throw Error("此模块没有可锁定的 AHB 地址窗口。");
        }
        if (Values.IsDefault || Sources.IsDefault || Targets.IsDefault || Words.IsDefault ||
            Values.Length != layout.Parameters.Length || Sources.Length != layout.Inputs.Length ||
            Targets.Length != layout.Outputs.Length || Words.Length != layout.Registers.Length ||
            Sources.Concat(Targets).Any(string.IsNullOrWhiteSpace))

        {
            throw Error("模块的参数、连线或寄存器数量与清单不符。");
        }
        for (var i = 0; i < Values.Length; i++)
        {
            var p = layout.Parameters[i];
            if (Values[i] < p.Minimum || Values[i] > p.Maximum)

            {
                throw Error($"{p.Label} 范围为 {p.Minimum}–{p.Maximum}。");
            }
        }
    }
}
