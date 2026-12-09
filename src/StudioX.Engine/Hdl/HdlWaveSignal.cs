namespace StudioX.Engine.Hdl;

using System.Globalization;

/// <summary>一条层级信号及其按时间排序的数值变化。</summary>
public sealed record HdlWaveSignal(string Name, int Width, HdlWaveChange[] Changes)
{
    internal (string BaseName, int Left, int Right)? DeclaredRange
    {
        get; init;
    }

    // VCD 的二进制串从声明左端排到右端，左端不一定是数值较大的索引。
    public int BitIndexAt(int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ordinal, Width);
        return DeclaredRange is { } range
            ? range.Left < range.Right ? range.Left + ordinal : range.Left - ordinal
            : Width - 1 - ordinal;
    }

    public string BitName(int bitIndex)
    {
        _ = OffsetFromRight(bitIndex);
        return string.Create(CultureInfo.InvariantCulture, $"{DeclaredRange?.BaseName ?? Name}[{bitIndex}]");
    }

    public HdlWaveTrace GetTrace() => HdlWaveTrace.Whole(Changes);
    public HdlWaveTrace GetBitTrace(int bitIndex) => HdlWaveTrace.Bit(Changes, OffsetFromRight(bitIndex));

    private int OffsetFromRight(int bitIndex)
    {
        var right = DeclaredRange?.Right ?? 0;
        var distance = DeclaredRange is { } range && range.Left < right
            ? (long)right - bitIndex : (long)bitIndex - right;
        if (distance < 0 || distance >= Width)
        {
            throw new ArgumentOutOfRangeException(nameof(bitIndex));
        }
        return (int)distance;
    }
}
