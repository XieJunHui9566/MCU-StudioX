namespace StudioX.Application.Mcp;

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using StudioX.Engine;
using StudioX.Foundation;
using static StudioX.Engine.Ag32SoftIpKind;

/// <summary>输入只描述画布增量。保留未涉及的实例、版本快照和手写端口，不接受源码、路径或生成区。</summary>
internal sealed record Ag32InterconnectEdits
{
    public string? Example
    {
        get; init;
    }
    public string? SwitchVersion
    {
        get; init;
    }
    public Block[] Upsert { get; init; } = [];
    public string[] Remove { get; init; } = [];
    public Wire[] Connect { get; init; } = [];
    public string[] Disconnect { get; init; } = [];

    internal sealed record Wire(string Port, string? Gpio = null, string? Direction = null,
        int? Width = null, int? Initial = null, bool? RegisterWrite = null);

    internal sealed record Block(string Name, string? Id = null, string? CloneFrom = null, string? PackageId = null,
        Dictionary<string, int>? Parameters = null, string? Source = null, string? Target = null,
        Dictionary<string, string>? Inputs = null, Dictionary<string, string>? Outputs = null,
        int? Word = null, int? WindowOffset = null, Bank? Map = null);

    internal sealed record Word(int? Offset = null, string? Access = null);
    internal sealed record Bank(Dictionary<int, Word>? Words = null, int? StatusOffset = null,
        int? Interrupt = null, uint? InterruptMask = null, bool? LogicOnly = null);

    private static readonly JsonSerializerOptions Input = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 12,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private static StudioXException Error(string message) => new("AG32_INTERCONNECT_INPUT", message);

    internal static Ag32InterconnectEdits Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 32768)
        {
            throw Error("请提供不超过 32768 字符的画布增量。");
        }
        try
        {
            var edit = JsonSerializer.Deserialize<Ag32InterconnectEdits>(json, Input) ?? throw Error("画布增量不能为空。");
            if (edit.Upsert.Length > Ag32SoftIp.MaxInstances || edit.Connect.Length > 128 ||
                edit.Remove.Length > Ag32SoftIp.MaxInstances || edit.Disconnect.Length > 128)

            {
                throw Error("一次最多操作 32 个实例、128 条连线。");
            }
            Unique(edit.Remove.Concat(edit.Upsert.Select(p => p?.Name)));
            Unique(edit.Disconnect.Concat(edit.Connect.Select(c => c?.Port)));
            return edit;
        }
        catch (JsonException ex)
        {
            throw new StudioXException("AG32_INTERCONNECT_INPUT", "画布增量格式无效。" + ex.Message, ex);
        }

        static void Unique(IEnumerable<string?> names)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in names)

            {
                if (name == null || !Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]{0,62}\z") || !seen.Add(name))

                {
                    throw Error("模块名、端口名不能为空、重复或同时编辑和删除。");
                }
            }
        }
    }

    internal (Ag32SoftIp[] Instances, Ag32InterconnectLink[] Links) Edit(Ag32PinPlanSnapshot snapshot,
        Func<string, Ag32IpPackage> resolve)
    {
        var plan = snapshot.Interconnect!;
        if (SwitchVersion != null)
        {
            if (Example != null || Upsert.Length + Remove.Length + Connect.Length + Disconnect.Length != 0)

            {
                throw Error("切换版本需单独预览，不能同时修改参数、实例或接线。");
            }
            return (Ag32IpVersions.Switch(plan.Ips, resolve(SwitchVersion)), plan.Links);
        }
        if (Example != null && plan.Ips.Length != 0)
        {
            throw Error("示例只能载入空 IP 画布，请用 upsert 增量修改已有设计。");
        }
        var blocks = (Example switch
        {
            null => plan.Ips,
            "interlock" => Ag32PinPlanService.InterlockExample(),
            "interlock8" => Ag32PinPlanService.InterlockExample(8),
            "handshake" => Ag32PinPlanService.HandshakeExample(),
            "shared" => Ag32PinPlanService.SharedBankExample(),
            "counter" => Ag32PinPlanService.CounterExample(),
            "peak" => Ag32PinPlanService.PeakExample(),
            _ => throw Error("未知示例，请先查询 ag32_ip_catalog。")
        }).ToList();
        foreach (var name in Remove)

        {
            if (blocks.RemoveAll(p => p.Name == name) == 0)
            {
                throw Error($"没有实例 {name}。");
            }
        }

        // 先建立寄存器组，再分配新外设。已挂载的窗口只在显式指定偏移时移动。
        foreach (var change in Upsert.OrderByDescending(p => p.Id == "registers" ||
                     blocks.Any(b => b.Name == p.Name && b.Kind == Registers)))
        {
            var index = blocks.FindIndex(p => p.Name == change.Name);
            var ip = index < 0 ? Create(change, blocks, plan.Ips, snapshot.Clocks.SysMhz, resolve) : blocks[index];
            if (index >= 0 && (change.CloneFrom != null || change.PackageId != null || change.Id != null && ip.Definition.Descriptor.Id != change.Id))

            {
                throw Error($"{change.Name} 已存在，不能隐式替换其类型或版本。");
            }
            if (ip.Kind == Open && ip.Settings == null)
            {
                throw Error("旧格式单参数包请在图形界面修改。");
            }
            ip = ip.Kind == Open ? EditOpen(ip, change) : EditNative(ip, change, blocks);
            if (index < 0)
            {
                blocks.Add(ip);
            }
            else
            {
                blocks[index] = ip;
            }
        }
        var instances = blocks.ToArray();
        foreach (var patch in Upsert.Where(p => p.WindowOffset.HasValue))
        {
            if (patch.WindowOffset < -1)
            {
                throw Error("windowOffset 需为非负字节偏移，-1 表示自动分配。");
            }
            instances = Ag32IpLayout.MoveWindow(instances, Array.FindIndex(instances, b => b.Name == patch.Name),
                patch.WindowOffset == -1 ? null : patch.WindowOffset);
        }
        var links = plan.Links.ToList();
        foreach (var name in Disconnect)

        {
            if (links.RemoveAll(l => l.Port.Name == name) == 0)
            {
                throw Error($"没有端口连线 {name}。");
            }
        }
        foreach (var change in Connect)
        {
            var old = plan.Links.FirstOrDefault(l => l.Port.Name == change.Port);
            var port = snapshot.VerilogPorts.FirstOrDefault(p => p.Name == change.Port);
            if (change.Width is < 1 or > 8 || change.Direction is not (null or "INPUT" or "OUTPUT"))

            {
                throw Error("端口宽度需为 1–8，方向为 INPUT 或 OUTPUT。");
            }
            port ??= new(change.Port, change.Direction ?? throw Error("新增顶层端口需指定 direction。"), (change.Width ?? 1) - 1, 0);
            var width = Math.Abs((long)port.Left - port.Right) + 1;
            if (width > 8 || change.Width.HasValue && change.Width != width ||
                change.Direction != null && change.Direction != port.Direction)

            {
                throw Error($"{change.Port} 的位宽或方向与当前声明不符。");
            }
            var gpio = change.Gpio ?? old?.Gpio ?? "auto";
            if (gpio != "auto" && !Regex.IsMatch(gpio, @"\AGPIO[0-9]{1,2}_[0-7]\z"))
            {
                throw Error("GPIO 需为 auto 或 GPIO4_0 等引脚。");
            }
            links.RemoveAll(l => l.Port.Name == change.Port);
            if (gpio == "auto")
            {
                gpio = Ag32PinPlanningService.FindInterconnectSpace(snapshot, [.. links], "GPIO4", (int)width)
                                ?? throw Error($"没有可分配给 {change.Port} 的 GPIO。");
            }
            links.Add(new(gpio, port, change.Initial ?? old?.Initial ?? 0)
            {
                RegisterWrite = change.RegisterWrite ?? old?.RegisterWrite ?? port.Direction == "INPUT"
            });
        }
        return (instances, [.. links]);
    }

    private static Ag32SoftIp Create(Block patch, List<Ag32SoftIp> blocks, Ag32SoftIp[] saved, decimal? mhz,
        Func<string, Ag32IpPackage> resolve)
    {
        if (new[] { patch.Id, patch.PackageId, patch.CloneFrom }.Count(s => s != null) != 1)

        {
            throw Error("新增实例请选用内置 id、当前会话的 packageId 或已保存开放包的 cloneFrom 实例名之一。");
        }
        var package = patch.PackageId != null ? resolve(patch.PackageId) : patch.CloneFrom == null
            ? Ag32BuiltInIp.Catalog().SingleOrDefault(p => p.Descriptor.Id == patch.Id)
            : saved.SingleOrDefault(p => p.Name == patch.CloneFrom && p.Settings != null)?.Package;
        if (package?.Layout is not { } layout)
        {
            throw Error("找不到内置 IP 或已挂载的多端口开放包。");
        }
        var bank = blocks.FindIndex(p => p.Kind == Registers);
        if (layout.Binding == null)
        {
            var config = layout.Defaults();
            if (!layout.Registers.IsEmpty)
            {
                if (bank < 0 || !layout.TryBind(blocks[bank], blocks, out config, out var updated))

                {
                    throw Error("请添加 AHB 寄存器组并预留足够的字和状态位。");
                }
                blocks[bank] = updated;
            }
            return new(patch.Name, Open, "ports", 0, "local")
            {
                Package = package,
                Settings = config
            };
        }
        var kind = Enum.Parse<Ag32SoftIpKind>(layout.Binding);
        var (source, target) = Defaults(kind);
        var ip = new Ag32SoftIp(patch.Name, kind, source, 0, target);
        foreach (var spec in layout.Parameters)

        {
            ip = Ag32BuiltInIp.WithParameter(ip, spec.Name, kind == OneWire && spec.Name == "MHZ" &&
                            mhz is >= 8 and <= 255 ? (int)mhz : spec.DefaultValue);
        }
        if (ip.OwnsWord && patch.Word == null)
        {
            if (bank < 0 || !Ag32AhbMap.TryAllocate(blocks[bank], blocks, [Ag32AhbAccess.RW], kind == Pwm, out var slots, out var updated))

            {
                throw Error("请添加 AHB 寄存器组并预留一个可用的 RW 字。");
            }
            blocks[bank] = updated;
            ip = ip with
            {
                Word = slots[0]
            };
        }
        return ip;
    }

    internal static (string Source, string Target) Defaults(Ag32SoftIpKind kind) => kind switch
    {
        Registers => ("AHB", "local"),
        Encoder => ("PAD", "position"),
        Pwm => ("off", "pads"),
        OneWire or Spi or Uart485 => ("PAD", "pads"),
        _ => ("MCU", "gpio")
    };

    private static Ag32SoftIp EditNative(Ag32SoftIp ip, Block patch, List<Ag32SoftIp> peers)
    {
        if (patch.Inputs != null || patch.Outputs != null || patch.WindowOffset.HasValue ||
            patch.Map != null && ip.Kind != Registers || patch.Word.HasValue && !ip.OwnsWord)

        {
            throw Error($"{ip.Name} 的专用接线不支持这些字段。请核对目录。");
        }
        foreach (var (name, value) in patch.Parameters ?? [])
        {
            var changed = Ag32BuiltInIp.WithParameter(ip, name, value);
            ip = ip.Kind == Registers ? Ag32AhbMap.Resize(ip, changed.Parameter, [.. peers]) : changed;
        }
        if (patch.Map is { } edit)
        {
            var map = ip.Map ?? new Ag32AhbMap();
            foreach (var (index, word) in edit.Words ?? [])
            {
                if (index < 0 || index >= ip.Parameter || word == null)
                {
                    throw Error("映射的字号超出寄存器组或缺少寄存器定义。");
                }
                var prior = map[index];
                var access = word.Access switch
                {
                    null => prior.Access,
                    "RW" => Ag32AhbAccess.RW,
                    "RO" => Ag32AhbAccess.RO,
                    "WO" => Ag32AhbAccess.WO,
                    _ => throw Error("寄存器权限仅支持 RW、RO 或 WO。")
                };
                map = map.WithWord(index, new(word.Offset ?? prior.Offset, access));
            }
            ip = ip with
            {
                LogicOnly = edit.LogicOnly ?? ip.LogicOnly,
                Map = map with
                {
                    StatusOffset = edit.StatusOffset ?? map.StatusOffset,
                    Interrupt = edit.Interrupt ?? map.Interrupt,
                    InterruptMask = edit.InterruptMask ?? map.InterruptMask
                }
            };
        }
        return ip with
        {
            Source = patch.Source ?? ip.Source,
            Target = patch.Target ?? ip.Target,
            Word = patch.Word ?? ip.Word
        };
    }

    private static Ag32SoftIp EditOpen(Ag32SoftIp ip, Block patch)
    {
        if (patch.Map != null || patch.Source != null || patch.Target != null || patch.Word.HasValue)

        {
            throw Error("开放包请使用具名 inputs、outputs 和 windowOffset 接线。");
        }
        var layout = ip.Package!.Layout!;
        var config = ip.Settings!;
        return ip with
        {
            Settings = config with
            {
                Values = Replace(config.Values, layout.Parameters.Select(p => p.Name), patch.Parameters),
                Sources = Replace(config.Sources, layout.Inputs.Select(p => p.Name), patch.Inputs),
                Targets = Replace(config.Targets, layout.Outputs.Select(p => p.Name), patch.Outputs)
            }
        };

        static System.Collections.Immutable.ImmutableArray<T> Replace<T>(System.Collections.Immutable.ImmutableArray<T> values,
            IEnumerable<string> keys, Dictionary<string, T>? changes)
        {
            if (changes == null)
            {
                return values;
            }
            var names = keys.ToList();
            foreach (var (key, value) in changes)
            {
                var i = names.IndexOf(key);
                if (i < 0 || value == null)
                {
                    throw Error($"参数或端口 {key} 不存在或值为空。");
                }
                values = values.SetItem(i, value);
            }
            return values;
        }
    }
}
