namespace StudioX.Engine;

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using static Ag32SoftIpDesign;

public sealed partial record Ag32IpLayout
{
    // 只有开放包的寄存器占用可移动窗口。专用包的窗口由各自接线方式解释。
    [JsonIgnore] public bool HasRegisterWindow => FormatVersion == 3 && Binding == null && !Registers.IsDefaultOrEmpty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WindowBytes
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Ag32IpResources? Resources
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Binding
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Ag32IpResources? AlternateResources
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<Ag32IpField> StatusFields
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<Ag32IpField> CommandFields
    {
        get; init;
    }

    private void ValidateContract()
    {
        if (Binding != null || Resources is { LutPerOwner: not 0 } || Resources?.Scale != null || AlternateResources != null ||
            !StatusFields.IsDefault || !CommandFields.IsDefault || Registers.Any(r => !r.WriteFields.IsDefault))

        {
            throw Error("专用硬件接口只能使用随程序发布的原始格式 3 包。");
        }
        if (FormatVersion == 2)
        {
            if (WindowBytes != null || Resources != null || Inputs.Concat(Outputs).Any(p => p.Interrupt) ||
                Registers.Any(r => r.Offset != null || r.Reset != null || !r.Fields.IsDefault))

            {
                throw Error("窗口、位域、复位值、IRQ 和资源模型需要格式 3。");
            }
            return;
        }
        if (WindowBytes is not int size || (HasRegisterWindow
                ? size is < 4 or > 2048 || (size & (size - 1)) != 0
                : size != 0))

        {
            throw Error("无寄存器时 windowBytes 必须为 0，有寄存器时必须是 4–2048 字节的二次幂。");
        }
        if (Inputs.Any(p => p.Interrupt) || Outputs.Any(p => p.Interrupt && (!HasRegisterWindow || p.Width != new Ag32IpWidth(1))))

        {
            throw Error("只有带寄存器的包能在固定 1 位输出上声明中断。纯逻辑输出可手动接到已有寄存器组的状态位。");
        }
        if (Resources is not { } model || model.Lut is < 0 or > 65535 || model.LutPerUnit is < 0 or > 65535 ||
            model.M9k is < 0 or > 256 || model.M9kPerUnit is < 0 or > 256 ||
            (model.Parameter == null ? model.LutPerUnit != 0 || model.M9kPerUnit != 0 :
                !Parameters.Any(p => p.Name == model.Parameter)))

        {
            throw Error("资源估算必须使用非负的基础开销和已声明的参数。");
        }
        var offsets = new HashSet<int>();
        var macros = new HashSet<string>();
        foreach (var reg in Registers)
        {
            if (reg.Name is "auto" or "break" or "case" or "char" or "const" or "continue" or "default" or "do" or
                "double" or "else" or "enum" or "extern" or "float" or "for" or "goto" or "if" or "inline" or "int" or
                "long" or "register" or "restrict" or "return" or "short" or "signed" or "sizeof" or "static" or "struct" or
                "switch" or "typedef" or "union" or "unsigned" or "void" or "volatile" or "while")

            {
                throw Error($"寄存器名 {reg.Name} 与 C 关键字冲突。");
            }
            int bits = MinimumBits(reg.Width);
            if (reg.Offset is not int offset || offset < 0 || (offset & 3) != 0 || offset >= size ||
                !offsets.Add(offset) || reg.Reset is not uint reset || reset > (uint.MaxValue >> (32 - bits)) ||
                reg.Fields.IsDefault || reg.Fields.Length > 32)

            {
                throw Error($"{reg.Name} 的偏移、复位值或位域清单无效。请核对最小位宽及窗口范围。");
            }
            uint mask = 0;
            foreach (var f in reg.Fields)
            {
                if (f == null || !Regex.IsMatch(f.Name ?? "", @"\A[a-z][a-z0-9_]{0,15}\z") ||
                    !macros.Add($"{reg.Name}_{f.Name}") || f.Lsb < 0 || f.Width < 1 || f.Width > bits || f.Lsb > bits - f.Width ||
                    (mask & FieldMask(f)) != 0)

                {
                    throw Error($"{reg.Name} 位域名称重复、范围越界或掩码重叠。");
                }
                mask |= FieldMask(f);
            }
        }
    }

    internal int MinimumBits(Ag32IpWidth width) => width.Parameter == null ? width.Bits :
        Parameters.Single(p => p.Name == width.Parameter).Minimum;

    internal static uint FieldMask(Ag32IpField f) => (uint.MaxValue >> (32 - f.Width)) << f.Lsb;

    private bool TryBindWindow(Ag32SoftIp bank, Ag32SoftIp[] blocks, Ag32IpSettings defaults,
        out Ag32IpSettings config, out Ag32SoftIp updated)
    {
        config = defaults;
        updated = bank;
        if (!Ag32AhbMap.TryAllocate(bank, blocks, [.. Registers.Select(r => r.Access)], false, out var slots, out var next,
            relocating: true))

        {
            return false;
        }
        var candidate = defaults with
        {
            Words = [.. slots]
        };
        var layout = new Ag32RegisterBank(blocks);
        var bits = blocks.SelectMany(b => b.StatusBits()).Select(t => t.Bit).ToHashSet();
        for (int i = 0; i < Outputs.Length; i++)
        {
            if (!Outputs[i].Interrupt)
            {
                continue;
            }
            var bit = Enumerable.Range(0, 32).Reverse().FirstOrDefault(b => layout.Reserved(b) == null && !bits.Contains(b), -1);
            if (bit < 0)
            {
                return false;
            }
            bits.Add(bit);
            candidate = candidate with
            {
                Targets = candidate.Targets.SetItem(i, $"status.{bit}")
            };
        }
        if (!TryPlace(next, blocks, candidate, null, out var placed, out var mapped))
        {
            return false;
        }
        config = placed;
        updated = mapped;
        return true;
    }

    // 自动布局只处理新实例或明确请求重新分配的实例。未用的窗口空洞也属于该实例。
    private bool TryPlace(Ag32SoftIp bank, Ag32SoftIp[] peers, Ag32IpSettings config, int? requested,
        out Ag32IpSettings result, out Ag32SoftIp mapped)
    {
        result = config;
        mapped = bank;
        var size = WindowBytes!.Value;
        var map = bank.Map ?? new Ag32AhbMap();
        var used = Enumerable.Range(0, bank.Parameter).Where(i => !config.Words.Contains(i))
            .Select(i => map[i].Offset).Append(map.StatusOffset).ToArray();
        bool Available(int start) => start >= 0 && start <= 4096 - size && start % size == 0 &&
            !used.Any(value => value >= start && value < start + size) &&
            !peers.Any(p => p.Settings?.WindowOffset is int other && other < start + size &&
                other + (long)(p.Package?.Layout?.WindowBytes ?? 0) > start);
        var offset = requested ?? Enumerable.Range(0, 4096 / size).Select(i => i * size).FirstOrDefault(Available, -1);
        if (!Available(offset))
        {
            return false;
        }
        for (int i = 0; i < Registers.Length; i++)

        {
            map = map.WithWord(config.Words[i], new(offset + Registers[i].Offset!.Value, Registers[i].Access));
        }
        mapped = bank with
        {
            Map = map
        };
        result = config with
        {
            WindowOffset = offset,
            Locked = requested.HasValue
        };
        return true;
    }

    public static Ag32SoftIp[] MoveWindow(Ag32SoftIp[] ips, int index, int? offset)
    {
        var copy = ips.ToArray();
        var bank = Array.FindIndex(copy, p => p.Kind == Ag32SoftIpKind.Registers);
        var ip = copy[index];
        if (bank < 0 || ip.Package?.Layout is not { HasRegisterWindow: true } layout ||
            !layout.TryPlace(copy[bank], copy.Where((_, i) => i != index).ToArray(), ip.Settings!, offset, out var settings, out var mapped))

        {
            throw Error("窗口未对齐、越界或与其它模块、状态字冲突。");
        }
        copy[bank] = mapped;
        copy[index] = ip with
        {
            Settings = settings
        };
        ValidateWindows(mapped, copy);
        return copy;
    }

    internal static void ValidateWindows(Ag32SoftIp bank, Ag32SoftIp[] ips)
    {
        foreach (var (ip, i) in ips.Select((ip, index) => (ip, index)))
        {
            if (ip.Settings is not { } config)
            {
                continue;
            }
            var layout = ip.Package!.Layout!;
            if (!layout.HasRegisterWindow)
            {
                continue;
            }
            if (config.WindowOffset == null || !layout.TryPlace(bank, ips.Where((_, j) => j != i).ToArray(),
                config, config.WindowOffset, out _, out var verified) || verified.Map != bank.Map)

            {
                throw Error($"{ip.Name} 窗口与寄存器映射不符，请在模块中调整基址，保留包内偏移。");
            }
        }
    }
}
