namespace StudioX.Engine.Hdl;

using System.Globalization;
using System.Numerics;

/// <summary>仅改变波形的显示方式。带 X/Z 的数值无法转换为整数时继续显示原始二进制。</summary>
public static class HdlWaveValues
{
    public enum Radix
    {
        Binary, Hex, Unsigned, Signed
    }

    public static string Format(string value, int width, Radix radix)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, 4096);
        if (value.Length == 0 || value.Length > width)
        {
            throw new ArgumentException("波形数值位宽无效。", nameof(value));
        }
        if (radix == Radix.Binary || width == 1)
        {
            return value;
        }
        var bits = value.PadLeft(width, value[0] is 'x' or 'z' ? value[0] : '0');
        if (radix == Radix.Hex)
        {
            Span<char> digits = stackalloc char[(width + 3) / 4];
            for (var i = 0; i < digits.Length; i++)
            {
                var end = width - 4 * i;
                var nibble = bits.AsSpan(Math.Max(0, end - 4), Math.Min(end, 4));
                if (nibble.ContainsAny('x', 'z'))
                {
                    if (nibble.ContainsAnyExcept(nibble[0]))
                    {
                        return "0b" + bits;
                    }
                    digits[^(i + 1)] = nibble[0];
                    continue;
                }
                var number = 0;
                foreach (var bit in nibble)
                {
                    number = number * 2 + bit - '0';
                }
                digits[^(i + 1)] = "0123456789ABCDEF"[number];
            }
            return "0x" + digits.ToString();
        }
        if (bits.AsSpan().ContainsAny('x', 'z'))
        {
            return "0b" + bits;
        }
        Span<byte> bytes = stackalloc byte[(width + 7) / 8];
        bytes.Clear();
        for (var i = 0; i < width; i++)

        {
            if (bits[^(i + 1)] == '1')
            {
                bytes[i / 8] |= (byte)(1 << (i % 8));
            }
        }
        var integer = new BigInteger(bytes, isUnsigned: true);
        if (radix == Radix.Signed && bits[0] == '1')
        {
            integer -= BigInteger.One << width;
        }
        return integer.ToString(CultureInfo.InvariantCulture);
    }

    public static bool TryParseTick(string text, decimal nanosecondsPerTick, long endTick, out long tick)
    {
        tick = 0;
        var input = text.Trim().ToLowerInvariant();
        var split = input.Length;
        while (split > 0 && char.IsLetter(input[split - 1]))
        {
            split--;
        }
        var unit = input[split..] switch
        {
            "fs" => .000001m,
            "ps" => .001m,
            "" or "ns" => 1m,
            "us" or "µs" or "μs" => 1000m,
            "ms" => 1_000_000m,
            "s" => 1_000_000_000m,
            _ => 0m
        };
        var number = input.AsSpan(0, split).TrimEnd();
        if (unit == 0 || nanosecondsPerTick <= 0 ||
            (!decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out var time) &&
             !decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out time)) ||
            time > decimal.MaxValue / Math.Max(1m, unit))
        {
            return false;
        }
        var ns = time * unit;
        if (ns > endTick * nanosecondsPerTick || ns % nanosecondsPerTick != 0)
        {
            return false;
        }
        tick = (long)(ns / nanosecondsPerTick);
        return true;
    }
}
