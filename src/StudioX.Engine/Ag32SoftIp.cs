namespace StudioX.Engine;

/// <summary>信号通过实例名和端点连接。编码器输入为成对的 PAD 或 MCU，输出经 position 读回。
/// PWM 的 Source 表示同步关断输入或 off，Target 选择互补封装脚 pads 或仅在逻辑内使用。</summary>
public sealed record Ag32SoftIp(string Name, Ag32SoftIpKind Kind, string Source, int Parameter, string Target)
{
    public const int MaxInstances = 32;
    public int Channels { get; init; } = 1;
    public int Divider { get; init; } = 1;
    public int Word
    {
        get; init;
    }
    public int DeadTicks
    {
        get; init;
    }
    public bool Center
    {
        get; init;
    }
    public int Mode
    {
        get; init;
    }
    public int LeadTicks
    {
        get; init;
    }
    public int TailTicks
    {
        get; init;
    }
    public int ActiveTicks
    {
        get; init;
    }
    public int IdleTicks
    {
        get; init;
    }
    public bool Inverted
    {
        get; init;
    }
    public bool LsbFirst
    {
        get; init;
    }
    public bool StrongPullup
    {
        get; init;
    }
    public bool LogicOnly
    {
        get; init;
    }
    public Ag32AhbMap? Map
    {
        get; init;
    }
    internal bool IsExpandedBank => Kind == Ag32SoftIpKind.Registers && Parameter > Ag32AhbMap.BaseWords;
    internal Ag32AhbMap? DecodeMap => Map ?? (IsExpandedBank ? new() : null);
    // 即使只有一个普通字，HREADYOUT 也要经过 RV32 固定端点返回 HREADY。
    // 保护地址/等待寄存器并检查完整时序覆盖，不能以字数或是否挂外设作为条件。
    // 独立同步链也不能做跨触发器重定时，否则实际采样级数可能与清单不一致。
    internal bool NeedsRegisteredPaths => OwnsWord || Kind is Ag32SoftIpKind.Registers or Ag32SoftIpKind.Sync ||
        Settings?.Targets.Contains("pads") == true;
    public Ag32IpPackage? Package
    {
        get; init;
    }
    // 旧工程只保存专用接线参数。读取时解析同一内置包，不为每个实例重复嵌入 RTL。
    [System.Text.Json.Serialization.JsonIgnore]
    public Ag32IpPackage Definition => Kind == Ag32SoftIpKind.Open ? Package! : Ag32BuiltInIp.For(Kind);
    public Ag32IpSettings? Settings
    {
        get; init;
    }
    public bool IsSerial => Kind is Ag32SoftIpKind.Uart485 or Ag32SoftIpKind.Spi or Ag32SoftIpKind.OneWire;
    internal bool UsesMailbox => IsSerial || Kind == Ag32SoftIpKind.Open && (Package?.Access != null || Settings?.Words.Length > 0);
    public bool OwnsWord => UsesMailbox || Kind == Ag32SoftIpKind.Pwm;
    public IEnumerable<int> WordIndices => Settings != null ? Settings.Words : OwnsWord ? [Word] : [];
    public IEnumerable<string> InputSources => Settings != null ? Settings.Sources : [Source];
    public string RegisterName(int slot)
    {
        var index = Settings?.Words.IndexOf(slot) ?? -1;
        return index < 0 ? Name : Name + "." + Package!.Layout!.Registers[index].Name;
    }
    internal Ag32AhbAccess RequiredAccess(int slot) => Settings != null ?
        Package!.Layout!.Registers[Settings.Words.IndexOf(slot)].Access : Package?.Access ?? Ag32AhbAccess.RW;
    public int SignalWidth(string signal)
    {
        if (Package?.Layout is { } layout && Settings != null)

        {
            foreach (var output in layout.Outputs)

            {
                if (signal == Name + "." + output.Name)
                {
                    return layout.Width(output.Width, Settings);
                }
            }
        }
        return 1;
    }
    public IEnumerable<(int Bit, string Signal)> StatusBits()
    {
        if (Settings != null && Package?.Layout is { } layout)
        {
            for (var i = 0; i < Settings.Targets.Length; i++)

            {
                if (Settings.Targets[i].StartsWith("status.", StringComparison.Ordinal) &&
                                    int.TryParse(Settings.Targets[i].AsSpan(7), out var first))
                {
                    var output = layout.Outputs[i];
                    var width = layout.Width(output.Width, Settings);
                    for (var b = 0; b < Math.Clamp(width, 0, 32); b++)

                    {
                        yield return (first + b, $"{Name}.{output.Name}" + (width == 1 ? "" : $"[{b}]"));
                    }
                }
            }
        }
        else if (Target.StartsWith("status.", StringComparison.Ordinal) && int.TryParse(Target.AsSpan(7), out var bit))

        {
            yield return (bit, Name + ".out");
        }
    }
    public bool ExposesWordBit(int bit) => bit is >= 0 and < 32 && !UsesMailbox &&
        (Kind != Ag32SoftIpKind.Pwm || bit <= 16);
    // 旧字号的故障位保持 28–31，扩展字从 27 向低位分配。
    public static int FaultBit(int word) => word < Ag32AhbMap.BaseWords ? 28 + word : 31 - word;
    public int PwmFaultBit => FaultBit(Word);
    public bool ReservesStatus(int bit) => Kind switch
    {
        Ag32SoftIpKind.Encoder => bit is >= 0 and < 23,
        Ag32SoftIpKind.Pwm => bit == PwmFaultBit,
        _ => false
    };
    public string Pin(string suffix) => $"ip_{Name}_{suffix}";
    public bool UsesPads => Source == "PAD" || Target == "pads" || Settings?.Targets.Contains("pads") == true;
    public string Input => $"ip_{Name}_in";
    public string Output => $"ip_{Name}_out";
    public string Ack => $"ip_{Name}_ack";
    public string Wire => $"sx_ip_{Name}";
    public IEnumerable<string> Signals() => Ag32SoftIpDesign.Outputs(this);
}
