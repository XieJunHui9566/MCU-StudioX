using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using StudioX.Engine;
using StudioX.Foundation;

internal static class LegacyMdkLibraryChecks
{
    public static async Task RunAsync(string root)
    {
        string[] hard = ["-mcpu=cortex-m4", "-mthumb", "-mfpu=fpv4-sp-d16", "-mfloat-abi=hard"];
        var copy = Directory.CreateDirectory(Path.Combine(root, "库兼容性")).FullName;
        var path = Path.Combine(copy, "算法.lib");
        var archive = Fixture();
        await File.WriteAllBytesAsync(path, archive);
        if ((await Validate(hard)).Types != LegacyMdkLibrary.Abi.None)

        {
            throw new InvalidOperationException("Missing type attributes must not imply a width.");
        }
        await Reject(archive, ["-mcpu=cortex-m3", "-mthumb"]);
        await Reject(archive, ["-mcpu=cortex-m4", "-mthumb", "-mfloat-abi=soft"]);
        await Reject("!<thin>\n"u8.ToArray(), hard);
        await Reject("INPUT(../../external.o)"u8.ToArray(), hard);
        await Reject(archive[..^1], hard);

        const int memberOffset = 8 + 60 + 10;
        var badIndex = archive.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(badIndex.AsSpan(72), memberOffset + 1);
        await Reject(badIndex, hard);
        // 第一个对象完全正常，第二个对象的非 ARM 架构或不兼容浮点约定仍须拦下。
        var second = archive[memberOffset..];
        second[60 + 18] = 3;
        await Reject([.. archive, .. second], hard);
        second[60 + 18] = 40;
        second[^1] = 0;
        await Reject([.. archive, .. second], hard);
        await Reject(Fixture(18, 1), hard);
        await Reject(Fixture(26, 4), hard);
        var compact = Fixture(18, 2, 26, 1);
        await File.WriteAllBytesAsync(path, compact);
        if ((await Validate(hard)).Types != (LegacyMdkLibrary.Abi.Wchar16 | LegacyMdkLibrary.Abi.EnumSmall))

        {
            throw new InvalidOperationException("Expected ARMCC short wchar_t and small enums.");
        }
        var large = Fixture(18, 4, 26, 2);
        await File.WriteAllBytesAsync(path, [.. compact, .. large[memberOffset..]]);
        var mixed = await Validate(hard);
        if (mixed.Types != (LegacyMdkLibrary.Abi.Wchar16 | LegacyMdkLibrary.Abi.Wchar32 |
            LegacyMdkLibrary.Abi.EnumSmall | LegacyMdkLibrary.Abi.Enum32))

        {
            throw new InvalidOperationException("A later archive member's attributes were lost.");
        }
        await File.WriteAllBytesAsync(path, Fixture(18, 0, 26, 3));
        if ((await Validate(hard)).Types != LegacyMdkLibrary.Abi.EnumPublic32)

        {
            throw new InvalidOperationException("Public interface enums must be distinguished from all 32-bit enums.");
        }
        if (LegacyMdkLibrary.LinkAdvice("uses 2-byte wchar_t yet the output is to use 4-byte wchar_t",
                "uses 32-bit enums yet the output is to use variable-size enums")?.Contains("wchar_t 和枚举") != true ||
            LegacyMdkLibrary.LinkAdvice("wchar_t", "warning: unused variable") != null)

        {
            throw new InvalidOperationException("Inaccurate ABI advice.");
        }
        Console.WriteLine("PASS MDK static library ABI, mixed archive, thin archive and malformed index checks.");

        Task<LegacyMdkLibrary> Validate(string[] flags) => LegacyMdkLibrary.ValidateAsync(copy, Path.GetFileName(path), flags, default);
        async Task Reject(byte[] bytes, string[] flags)
        {
            await File.WriteAllBytesAsync(path, bytes);
            try
            {
                await Validate(flags);
            }
            catch (StudioXException ex) when (ex.Code == "MDK_LIBRARY")
            {
                return;
            }
            throw new InvalidOperationException("Expected MDK_LIBRARY.");
        }
    }

    // 只构造兼容性检查所需的 ELF 头、节表和 Tag_File，不包含任何第三方代码。
    private static byte[] Fixture(params byte[] extra)
    {
        byte[] tags = [6, 13, 7, (byte)'M', 9, 2, 10, 6, 27, 1, 28, 1, .. extra];
        const int attributes = 52 + 40 * 2;
        var obj = new byte[attributes + 16 + tags.Length];
        "\u007fELF\u0001\u0001\u0001"u8.CopyTo(obj);
        obj[16] = 1;
        obj[18] = 40;
        obj[20] = 1;
        obj[32] = 52;
        obj[39] = 5;
        obj[40] = 52;
        obj[46] = 40;
        obj[48] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(obj.AsSpan(96), 0x70000003);
        obj[108] = attributes;
        obj[112] = (byte)(16 + tags.Length);
        obj[attributes] = (byte)'A';
        obj[attributes + 1] = (byte)(15 + tags.Length);
        "aeabi\0\u0001"u8.CopyTo(obj.AsSpan(attributes + 5));
        obj[attributes + 12] = (byte)(5 + tags.Length);
        tags.CopyTo(obj, attributes + 16);

        byte[] index = [0, 0, 0, 1, 0, 0, 0, 78, (byte)'x', 0];
        return [.. "!<arch>\n"u8, .. Header("/", index.Length), .. index, .. Header("x.o/", obj.Length), .. obj];

        static byte[] Header(string name, int length) => Encoding.ASCII.GetBytes(
            name.PadRight(16) + "0".PadRight(12) + "0     0     100644  " + length.ToString(CultureInfo.InvariantCulture).PadRight(10) + "`\n");
    }
}
