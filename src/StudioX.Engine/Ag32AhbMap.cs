namespace StudioX.Engine;

using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Serialization;
using static Ag32SoftIpDesign;
using static Ag32SoftIpKind;

/// <summary>逻辑字号用于接线，偏移用于总线译码。修改物理布局不改变连线索引。</summary>
public sealed record Ag32AhbMap
{
    public const uint BaseAddress = 0x60010000;
    internal static string AddressHex(int offset = 0) => (BaseAddress + offset).ToString("X8");
    public const int MaxWords = 16;
    internal const int BaseWords = 4;
    public static int DefaultOffset(int slot) => 4 * (slot < BaseWords ? slot : slot + 1);

    // 保留原有四字清单的序列化形式和状态字地址，仅在扩展字有自定义设置时保存。
    private static readonly ImmutableArray<Ag32AhbWord> Defaults =
        [.. Enumerable.Range(BaseWords, MaxWords - BaseWords).Select(i => new Ag32AhbWord(DefaultOffset(i)))];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<Ag32AhbWord> Extra
    {
        get; init;
    }
    private ImmutableArray<Ag32AhbWord> Extended => Extra.IsDefault ? Defaults : Extra;

    public bool Equals(Ag32AhbMap? other) => other != null && Word0 == other.Word0 && Word1 == other.Word1 &&
        Word2 == other.Word2 && Word3 == other.Word3 && StatusOffset == other.StatusOffset &&
        Interrupt == other.Interrupt && InterruptMask == other.InterruptMask && Extended.SequenceEqual(other.Extended);
    public override int GetHashCode() => HashCode.Combine(Word0, Word1, Word2, Word3, StatusOffset, Interrupt, InterruptMask);

    public Ag32AhbWord Word0 { get; init; } = new(0);
    public Ag32AhbWord Word1 { get; init; } = new(4);
    public Ag32AhbWord Word2 { get; init; } = new(8);
    public Ag32AhbWord Word3 { get; init; } = new(12);
    public int StatusOffset { get; init; } = 16;
    public int Interrupt { get; init; } = -1;
    public uint InterruptMask
    {
        get; init;
    }
    public Ag32AhbWord this[int index] => index switch
    {
        0 => Word0,
        1 => Word1,
        2 => Word2,
        3 => Word3,
        >= BaseWords and < MaxWords => Extended[index - BaseWords],
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    public Ag32AhbMap WithWord(int index, Ag32AhbWord word) => index switch
    {
        0 => this with { Word0 = word },
        1 => this with { Word1 = word },
        2 => this with { Word2 = word },
        3 => this with { Word3 = word },
        >= BaseWords and < MaxWords => WithExtra(Extended.SetItem(index - BaseWords, word)),
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    private Ag32AhbMap WithExtra(ImmutableArray<Ag32AhbWord> extra) =>
        this with
        {
            Extra = extra.SequenceEqual(Defaults) ? default : extra
        };

    // 先在副本上为整组接口分配，容量不足时不留下半个实例或重排旧地址。
    public static bool TryAllocate(Ag32SoftIp bank, IEnumerable<Ag32SoftIp> blocks,
        IReadOnlyList<Ag32AhbAccess> access, bool pwm, out int[] slots, out Ag32SoftIp updated)
        => TryAllocate(bank, blocks, access, pwm, out slots, out updated, relocating: false);

    internal static bool TryAllocate(Ag32SoftIp bank, IEnumerable<Ag32SoftIp> blocks,
        IReadOnlyList<Ag32AhbAccess> access, bool pwm, out int[] slots, out Ag32SoftIp updated,
        bool relocating)
    {
        slots = [];
        updated = bank;
        if (bank.Kind != Registers || bank.Parameter is < 1 or > MaxWords || access.Count > MaxWords)
        {
            return false;
        }
        if (access.Count == 0)
        {
            return true;
        }
        var ips = blocks.ToArray();
        bool CanRouteFault(int i)
        {
            var bit = Ag32SoftIp.FaultBit(i);
            return !ips.Any(p => p.ReservesStatus(bit) || p.StatusBits().Any(t => t.Bit == bit));
        }
        var map = bank.Map ?? new Ag32AhbMap();
        // 格式 3 窗口会重排选中字的偏移。即使没有片内连线，也不能挪走 MCU 已经按自定义地址访问的字。
        var free = Enumerable.Range(0, MaxWords).Where(i =>
            (!relocating || i >= bank.Parameter || map[i].Offset == DefaultOffset(i)) &&
            !ips.Any(p => p.WordIndices.Contains(i) ||
            p.InputSources.Any(s => s.StartsWith($"{bank.Name}.{i}.", StringComparison.Ordinal))) &&
            (!pwm || CanRouteFault(i))).ToList();
        var result = new int[access.Count];
        for (var i = 0; i < result.Length; i++)
        {
            var slot = free.FirstOrDefault(j => j < bank.Parameter && map[j].Access == access[i], -1);
            if (slot < 0)
            {
                slot = free.FirstOrDefault(j => bank.Map == null || j >= bank.Parameter, -1);
            }
            if (slot < 0)
            {
                return false;
            }
            result[i] = slot;
            free.Remove(slot);
            map = map.WithWord(slot, map[slot] with
            {
                Access = access[i]
            });
        }
        slots = result;
        updated = Resize(bank with
        {
            Map = bank.Map == null && map == new Ag32AhbMap() ? null : map
        },
            Math.Max(bank.Parameter, slots.Max() + 1), ips);
        return true;
    }

    public static Ag32SoftIp Resize(Ag32SoftIp bank, int count, Ag32SoftIp[]? peers = null)
    {
        if (count is < 1 or > MaxWords)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
        if (bank.Map is not { } map || count <= bank.Parameter)
        {
            return bank with
            {
                Parameter = count
            };
        }
        var used = Enumerable.Range(0, bank.Parameter).Select(i => map[i].Offset).Append(map.StatusOffset).ToHashSet();
        // 扩容时同样保护窗口内未占用的字，避免混挂时偷偷分配到保留地址。
        foreach (var ip in peers ?? [])

        {
            if (ip.Settings?.WindowOffset is int start && ip.Package?.Layout?.WindowBytes is int size)

            {
                for (int n = 0; n < size; n += 4)
                {
                    used.Add(start + n);
                }
            }
        }
        for (var i = bank.Parameter; i < count; i++)
        {
            if (map[i].Offset is >= 0 and <= 0xffc && map[i].Offset % 4 == 0 && used.Add(map[i].Offset))
            {
                continue;
            }
            var offset = Enumerable.Range(0, 1024).Select(n => 4 * n).FirstOrDefault(used.Add, -1);
            if (offset < 0)
            {
                return bank with
                {
                    Parameter = count,
                    Map = map
                };
            }
            map = map.WithWord(i, map[i] with
            {
                Offset = offset
            });
        }
        return bank with
        {
            Parameter = count,
            Map = map
        };
    }

    internal void Validate(Ag32SoftIp bank, Ag32SoftIp[] ips)
    {
        if (Extended.Length != Defaults.Length)
        {
            throw Error("扩展寄存器映射长度不正确。");
        }
        var offsets = new HashSet<int>();
        void Check(int offset)
        {
            if (offset is < 0 or > 0xffc || (offset & 3) != 0)

            {
                throw Error("寄存器偏移必须在 0x000–0xFFC 范围内且按 4 字节对齐。");
            }
            if (!offsets.Add(offset))
            {
                throw Error($"偏移 0x{offset:X2} 已被占用。");
            }
        }
        Check(StatusOffset);
        for (var i = 0; i < MaxWords; i++)
        {
            var word = this[i];
            if (word == null || !Enum.IsDefined(word.Access))
            {
                throw Error($"字 {i} 的读写权限无效。");
            }
            if (i >= bank.Parameter)
            {
                continue;
            }
            Check(word.Offset);
            var owner = ips.FirstOrDefault(p => p.WordIndices.Contains(i));
            if (owner != null && word.Access != owner.RequiredAccess(i))

            {
                throw Error($"字 {i} 已挂载 {owner.Name}，权限必须为 {owner.RequiredAccess(i)}。");
            }
            if (word.Access == Ag32AhbAccess.RO && ips.Any(p => p.InputSources.Any(s => s.StartsWith($"{bank.Name}.{i}.", StringComparison.Ordinal))))

            {
                throw Error($"字 {i} 已用作控制输入，不能配置为只读。");
            }
        }
        if (Interrupt is < -1 or > 3 || (Interrupt == -1) != (InterruptMask == 0))

        {
            throw Error("关闭中断时请清空掩码。启用时请选择 LOCAL_INT0–3 并设置非零状态掩码。");
        }
        uint used = 0;
        foreach (var ip in ips)
        {
            foreach (var (bit, _) in ip.StatusBits())
            {
                used |= 1u << bit;
            }
            if (ip.Kind == Pwm)
            {
                used |= 1u << ip.PwmFaultBit;
            }
            if (ip.Kind == Ag32SoftIpKind.Encoder)
            {
                used |= 0x7fffffu;
            }
        }
        if ((InterruptMask & ~used) != 0)

        {
            throw Error($"中断掩码引用空闲状态位 0x{InterruptMask & ~used:X8}，请先接线。");
        }
    }

    internal static void CheckRouting(Ag32SoftIp[] ips, IReadOnlyCollection<string> units)
    {
        var bank = ips.FirstOrDefault(p => p.Kind == Registers);
        if (bank == null)
        {
            return;
        }
        if (units.Contains("HyperRAM"))
        {
            throw Error("HyperRAM 已占用 mem_ahb，不能同时挂载寄存器组。");
        }
        if (bank.Map is { Interrupt: >= 0 } map && units.Contains($"LOCAL_INT{map.Interrupt}"))

        {
            throw Error($"LOCAL_INT{map.Interrupt} 已被外部输入占用，请选择其他中断线。");
        }
    }

    // 只展开当前配置。分支内是常量地址，非法索引、权限错误和空指针均不访问总线。
    internal void Header(StringBuilder code, Ag32SoftIp bank)
    {
        var b = "SX_" + bank.Name;
        var count = bank.Parameter;
        code.AppendLine($"#define {b}_BASE 0x{Ag32RegisterBank.Base}u");
        code.AppendLine($"#define {b}_WORDS {count}u");
        for (var i = 0; i < count; i++)

        {
            code.AppendLine($"#define {b}_WORD{i}_OFFSET 0x{this[i].Offset:X2}u /* {this[i].Access} */");
        }
        code.AppendLine($"#define {b}_STATUS_OFFSET 0x{StatusOffset:X2}u");
        code.AppendLine("typedef struct {");
        string Member(int i) => bank.Map == null && i < BaseWords ? $"words[{i}]" : $"word{i}";
        int end = 0;
        foreach (var i in Enumerable.Range(-1, count + 1).OrderBy(i => i == -1 ? StatusOffset : this[i].Offset))
        {
            var address = i == -1 ? StatusOffset : this[i].Offset;
            if (address > end)
            {
                code.AppendLine($"    uint32_t reserved{end}[(0x{address:X}u - {end}u) / 4u];");
            }
            if (i == -1)
            {
                code.AppendLine("    union { volatile const uint32_t status; volatile uint32_t command; } events;");
            }
            else if (bank.Map == null && i < BaseWords)
            {
                if (i == 0)
                {
                    code.AppendLine("    volatile uint32_t words[4];");
                }
            }
            else
            {
                code.AppendLine($"    volatile {(this[i].Access == Ag32AhbAccess.RO ? "const " : "")}uint32_t word{i}; /* {this[i].Access} */");
            }
            end = address + 4;
        }
        code.AppendLine($"}} {b}_Registers;");
        code.AppendLine($"#define {b}_IO (({b}_Registers *){b}_BASE)");
        code.AppendLine($"static inline int {b}_Write(uint32_t index, uint32_t value)\n{{\n    (void)value;\n    switch (index) {{");
        for (var i = 0; i < count; i++)

        {
            if (this[i].Access != Ag32AhbAccess.RO)
            {
                code.AppendLine($"    case {i}u: {b}_IO->{Member(i)} = value; return 1;");
            }
        }
        code.AppendLine("    default: return 0;\n    }\n}");
        code.AppendLine($"static inline int {b}_Read(uint32_t index, uint32_t *value)\n{{\n    if (!value) return 0;\n    switch (index) {{");
        for (var i = 0; i < count; i++)

        {
            if (this[i].Access != Ag32AhbAccess.WO)
            {
                code.AppendLine($"    case {i}u: *value = {b}_IO->{Member(i)}; return 1;");
            }
        }
        code.AppendLine("    default: return 0;\n    }\n}");
        code.AppendLine(Ag32BuiltInIp.Driver(bank, mapped: true));
        if (Interrupt < 0)
        {
            return;
        }
        code.AppendLine($"#define {b}_IRQn LOCAL_INT{Interrupt}_IRQn");
        code.AppendLine($"#define {b}_ISR LOCAL_INT{Interrupt}_isr");
        code.AppendLine($"#define {b}_IRQ_MASK 0x{InterruptMask:X8}u");
        code.AppendLine($"static inline uint32_t {b}_IrqSources(void) {{ return {b}_Status() & {b}_IRQ_MASK; }}");
        code.AppendLine($"static inline void {b}_EnableIrq(void) {{ INT_EnableIntLocal({b}_IRQn); }}");
        code.AppendLine($"static inline void {b}_DisableIrq(void) {{ INT_DisableIntLocal({b}_IRQn); }}");
    }
}
