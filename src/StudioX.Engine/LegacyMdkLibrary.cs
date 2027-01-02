namespace StudioX.Engine;

using System.Buffers.Binary;
using System.Globalization;
using StudioX.Foundation;

/// <summary>仅向链接器交付自包含 ar 和匹配当前目标的 ARM EABI 可重定位对象。符号依赖仍由 GNU ld 诊断。</summary>
internal sealed record LegacyMdkLibrary(string RelativePath, LegacyMdkLibrary.Abi Types)
{
    // addenda32 的文件级属性只声明对象的编译约定，不能证明实际调用使用了该类型。
    [Flags]
    internal enum Abi
    {
        None = 0, Wchar16 = 1, Wchar32 = 2, EnumSmall = 4, Enum32 = 8, EnumPublic32 = 16
    }

    internal string TypeSummary
    {
        get
        {
            var wchar = (Types & (Abi.Wchar16 | Abi.Wchar32)) switch
            {
                Abi.Wchar16 => "2 字节",
                Abi.Wchar32 => "4 字节",
                Abi.None => "未声明使用",
                _ => "混用 2 和 4 字节"
            };
            var enums = (Types & (Abi.EnumSmall | Abi.Enum32 | Abi.EnumPublic32)) switch
            {
                Abi.EnumSmall => "最小容器",
                Abi.Enum32 => "32 位",
                Abi.EnumPublic32 => "公开接口 32 位",
                Abi.None => "未声明使用",
                _ => "多种约定"
            };
            return $"wchar_t {wchar}，枚举 {enums}";
        }
    }

    // ar 中可能混有从未参与链接的成员。按 ld 实际报告的冲突提示，保留原始库名和成员诊断。
    internal static string? LinkAdvice(string stdout, string stderr)
    {
        bool Reported(string text) => stdout.Contains(text, StringComparison.Ordinal) || stderr.Contains(text, StringComparison.Ordinal);
        var wide = Reported("byte wchar_t yet the output is to use");
        var enums = Reported("enums yet the output is to use");
        if (!wide && !enums)
        {
            return null;
        }
        var affected = wide && enums ? "wchar_t 和枚举" : wide ? "wchar_t" : "枚举";
        return $"静态库与当前目标的 {affected} 宽度约定不同。请核对上方库接口的参数、返回值和结构体字段。" +
            "若跨库传递这些类型，请在根 CMakeLists.txt 中换用同版本、同浮点约定的 GCC 库或从源码重编。";
    }

    internal static async Task<LegacyMdkLibrary> ValidateAsync(string root, string relative, string[] cpuFlags, CancellationToken token)
    {
        var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, relative), 32 * 1024 * 1024, "MDK_LIBRARY", token);
        try
        {
            return new(relative, CheckArchive(bytes, cpuFlags, token));
        }
        catch (InvalidDataException ex)
        {
            throw new StudioXException("MDK_LIBRARY", $"静态库 {relative} 无法迁移。{ex.Message} 请改用与目标匹配的 ARM GCC 静态库或源码。", ex);
        }
    }

    private static Abi CheckArchive(ReadOnlySpan<byte> data, string[] flags, CancellationToken token)
    {
        // 整个输入都要检查。不能只看 .lib 后缀或首个成员，thin ar 中的路径还可能指向工程外。
        if (!data.StartsWith("!<arch>\n"u8))

        {
            throw new InvalidDataException("需要普通 ar 归档，不支持薄归档或链接脚本。");
        }
        ReadOnlySpan<byte> names = default, index = default;
        var members = new HashSet<int>();
        var types = Abi.None;
        for (var offset = 8; offset < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            var header = data[offset..];
            if (header.Length < 60 || !header.Slice(58, 2).SequenceEqual("`\n"u8))
            {
                throw Corrupt();
            }
            var name = header[..16].TrimEnd((byte)' ');
            var length = Number(header.Slice(48, 10).TrimEnd((byte)' '));
            if (name.IsEmpty || length == 0 || length > header.Length - 60)
            {
                throw Corrupt();
            }
            var body = header.Slice(60, length);
            if (name.SequenceEqual("/"u8))
            {
                if (offset != 8 || length < 4)
                {
                    throw Corrupt();
                }
                index = body;
            }
            else if (name.SequenceEqual("//"u8))
            {
                if (!names.IsEmpty || members.Count != 0)
                {
                    throw Corrupt();
                }
                names = body;
            }
            else
            {
                if (name[0] == '/')
                {
                    var start = Number(name[1..]);
                    if (start >= names.Length || (start > 0 && names[start - 1] != '\n') ||
                        names[start..Math.Min(start + 1024, names.Length)].IndexOf("/\n"u8) <= 0)
                    {
                        throw Corrupt();
                    }
                }
                else if (name[^1] != '/' || name.StartsWith("#1/"u8))
                {
                    throw Corrupt();
                }
                if (members.Count == 65536)
                {
                    throw Corrupt();
                }
                members.Add(offset);
                types |= CheckObject(body, flags);
            }
            offset += 60 + length;
            if ((offset & 1) != 0 && (offset == data.Length || data[offset++] != '\n'))
            {
                throw Corrupt();
            }
        }

        // 索引为大端，偏移必须落到已检查的成员头，不允许指向成员数据内部。
        if (members.Count == 0 || index.IsEmpty)
        {
            throw Corrupt();
        }
        var count = BinaryPrimitives.ReadUInt32BigEndian(index);
        if (count is 0 or > 1_000_000 || 4 + count * 5 > index.Length)
        {
            throw Corrupt();
        }
        index = index[4..];
        for (var i = 0; i < count; i++, index = index[4..])

        {
            if (!members.Contains((int)BinaryPrimitives.ReadUInt32BigEndian(index)))
            {
                throw Corrupt();
            }
        }
        if (index[^1] != 0 || index.Count((byte)0) < count)
        {
            throw Corrupt();
        }
        return types;
    }

    private static Abi CheckObject(ReadOnlySpan<byte> obj, string[] flags)
    {
        if (obj.Length < 52 || !obj.StartsWith("\u007fELF\u0001\u0001\u0001"u8) ||
            U16(obj, 16) != 1 || U16(obj, 18) != 40 || U32(obj, 20) != 1 || U32(obj, 36) != 0x05000000)

        {
            throw new InvalidDataException("库中含非标准对象，要求小端 ARM ELF32 EABI5。");
        }
        var offset = U32(obj, 32);
        var count = U16(obj, 48);
        if (U16(obj, 40) != 52 || U16(obj, 44) != 0 || U16(obj, 46) != 40 || offset < 52 ||
            offset + (ulong)count * 40 > (ulong)obj.Length || U16(obj, 50) >= count)
        {
            throw Corrupt();
        }
        Abi? attributes = null;
        for (var i = 1; i < count; i++)
        {
            var section = obj[((int)offset + i * 40)..];
            var type = U32(section, 4);
            if (type == 8)
            {
                continue;
            } // SHT_NOBITS 不占文件空间。
            var start = U32(section, 16);
            var length = U32(section, 20);
            if ((ulong)start + length > (ulong)obj.Length)
            {
                throw Corrupt();
            }
            if (type != 0x70000003)
            {
                continue;
            } // SHT_ARM_ATTRIBUTES
            if (attributes.HasValue)
            {
                throw Corrupt();
            }
            attributes = CheckAttributes(obj.Slice((int)start, (int)length), flags);
        }
        return attributes ?? throw new InvalidDataException("缺少 ARM 架构和浮点属性。");
    }

    private static Abi CheckAttributes(ReadOnlySpan<byte> attributes, string[] flags)
    {
        if (attributes.IsEmpty || attributes[0] != 'A')
        {
            throw Corrupt();
        }
        Abi? found = null;
        for (var data = attributes[1..]; !data.IsEmpty;)
        {
            if (data.Length < 5)
            {
                throw Corrupt();
            }
            var size = U32(data, 0);
            if (size < 5 || size > data.Length)
            {
                throw Corrupt();
            }
            var vendor = data[4..(int)size];
            data = data[(int)size..];
            if (!vendor.StartsWith("aeabi\0"u8))
            {
                continue;
            }
            // 只处理单个 Tag_File。节级、符号级覆盖不适合直接视为整个对象的属性。
            var file = vendor[6..];
            if (found.HasValue || file.Length < 5 || file[0] != 1 || U32(file, 1) != file.Length)
            {
                throw Corrupt();
            }
            found = CheckAbi(file[5..], flags);
        }
        return found ?? throw new InvalidDataException("找不到 aeabi 文件级属性。");
    }

    private static Abi CheckAbi(ReadOnlySpan<byte> data, string[] flags)
    {
        // 仅接受 Arm addenda32 中常用的枚举（单字节 ULEB128）和字符串。未知扩展不能猜长度跳过。
        Span<byte> values = stackalloc byte[47];
        values.Clear();
        ulong seen = 0;
        while (!data.IsEmpty)
        {
            var tag = data[0];
            data = data[1..];
            if (tag is 4 or 5 or 67)
            {
                var end = data.IndexOf((byte)0);
                if (end < 0)
                {
                    throw Corrupt();
                }
                data = data[(end + 1)..];
                continue;
            }
            if (tag is not (>= 6 and <= 31 or 34 or 36 or 38 or 44 or 46) || data.IsEmpty || data[0] >= 128 ||
                (seen & 1UL << tag) != 0)
            {
                throw Corrupt();
            }
            seen |= 1UL << tag;
            values[tag] = data[0];
            data = data[1..];
        }
        var core = values[6] switch
        {
            11 or 12 => flags.Contains("-mcpu=cortex-m0") || flags.Contains("-mcpu=cortex-m0plus"),
            10 => flags.Contains("-mcpu=cortex-m3"),
            13 => flags.Contains("-mcpu=cortex-m4") || flags.Contains("-mcpu=cortex-m7"),
            16 => flags.Contains("-mcpu=cortex-m23"),
            17 => flags.Contains("-mcpu=cortex-m33"),
            _ => false
        };
        // v8-M 允许由 CPU_arch 直接表示 M profile。拒绝 ARM、SIMD 和额外的指令集扩展。
        var profile = values[7] == 'M' || values[7] == 0 && values[6] is 16 or 17;
        if (!core || !profile || values[8] != 0 || values[9] is < 1 or > 3 || values[11] != 0 ||
            values[12] != 0 || values[36] > 1 || values[44] > 1 || values[46] != 0)

        {
            throw new InvalidDataException("库的 CPU 架构、Thumb 指令集或扩展与当前目标不符。");
        }
        if (values[13] > 1 || values[14] is not (0 or 3) || values[29] != 0)

        {
            throw new InvalidDataException("库需要不同的平台调用约定或专用 R9 寄存器。");
        }

        // VFP_args=3 明确兼容两种传参方式。单精度核另需 HardFP_use=1，不能仅凭参数 ABI 接受双精度指令。
        var hard = flags.Contains("-mfloat-abi=hard");
        var matchingArgs = values[28] == (hard ? 1 : 0) || values[28] == 3;
        var instructions = values[10] switch
        {
            0 => values[27] == 0 && values[36] == 0,
            6 => hard && values[27] == 1 && (flags.Contains("-mfpu=fpv4-sp-d16") || flags.Contains("-mfpu=fpv5-sp-d16")),
            8 => hard && values[27] == 1 && flags.Contains("-mfpu=fpv5-sp-d16"),
            _ => false
        };
        if (!matchingArgs || !instructions)

        {
            throw new InvalidDataException("库的浮点调用约定、精度或 FPU 指令集与当前目标不符。");
        }

        var wchar = values[18] switch
        {
            0 => Abi.None,
            2 => Abi.Wchar16,
            4 => Abi.Wchar32,
            _ => throw new InvalidDataException("库中的 wchar_t 宽度属性无效。")
        };
        var enums = values[26] switch
        {
            0 => Abi.None,
            1 => Abi.EnumSmall,
            2 => Abi.Enum32,
            3 => Abi.EnumPublic32,
            _ => throw new InvalidDataException("库中的枚举容器属性无效。")
        };
        return wchar | enums;
    }

    private static int Number(ReadOnlySpan<byte> text) =>
        !text.Contains((byte)0) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number : throw Corrupt();

    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    private static InvalidDataException Corrupt() => new("无法确认 ar 索引、ELF 节表或 ARM 构建属性。");
}
