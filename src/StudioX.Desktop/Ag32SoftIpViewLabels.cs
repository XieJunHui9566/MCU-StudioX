namespace StudioX.Desktop;

using StudioX.Engine;
using static StudioX.Engine.Ag32SoftIpKind;

internal static class Ag32SoftIpViewLabels
{
    internal sealed record Endpoint(string Key, Ag32SoftIpKind? Kind = null, int Width = 1)
    {
        private string Range(string bit) => Width is > 1 and <= 32 && int.TryParse(bit, out var start)
            ? $"[{start + Width - 1}:{start}]" : $"[{bit}]";

        public override string ToString() => Key switch
        {
            "MCU" => "MCU 写入 · GPIO",
            "zero" => "常量 0",
            "PAD" => "新建封装脚输入",
            "AHB" => "MCU · mem_ahb",
            "pads" when Kind == Spi => "MOSI / SCK / CS",
            "pads" when Kind == OneWire => "应答 / 完成 / 故障",
            "pads" when Kind == Uart485 => "TX / DE",
            "pads" when Kind == Pwm => "互补封装脚 H / L",
            "pads" => $"封装脚输出 · {Width} 脚",
            "off" => "不接关断信号",
            "position" => "AHB · 位置与状态",
            "local" => "仅供逻辑使用",
            "gpio" => "MCU 读取 · GPIO",
            _ when Key.StartsWith("status.", StringComparison.Ordinal) => Width > 1 ?
                "AHB 状态 " + Range(Key[7..]) : $"AHB 状态位 {Key[7..]}",
            _ when Key.StartsWith("port.", StringComparison.Ordinal) => $"输入 · {Key[5..]}",
            _ when Key.Split('.') is [var name, var word, var bit] => $"{name} · 字 {word}{Range(bit)}",
            _ => Key
        };
    }

    internal static string Label(Ag32SoftIpKind kind) =>
        kind == Open ? "开放软 IP" : Ag32BuiltInIp.For(kind).Descriptor.Title;

    internal static string ParameterName(Ag32SoftIpKind kind) => kind switch
    {
        Sync => "同步级数",
        Debounce => "连续稳定拍数 · 1–16777216",
        Edge => "捕获条件",
        Encoder => "独立通道数",
        Pwm => "对齐方式",
        Uart485 => "帧格式",
        Spi => "时钟模式",
        OneWire => "读采样点 · 从时隙起始算起",
        _ => "32 位寄存器数"
    };

    internal static (string Label, int Value)[] Modes(Ag32SoftIpKind kind) => kind switch
    {
        Sync => [("2 级", 2), ("3 级", 3)],
        Edge => [("上升沿", 1), ("下降沿", 2), ("双边沿", 3)],
        Encoder => [("1 路", 1), ("2 路", 2), ("3 路", 3), ("4 路", 4)],
        Pwm => [("边沿对齐", 0), ("中心对齐", 1)],
        Uart485 => [("8N1", 0), ("8E1", 1), ("8O1", 2), ("8N2", 3)],
        Spi => [("0 · ↑ 采样", 0), ("1 · ↓ 采样", 1), ("2 · ↓ 采样", 2), ("3 · ↑ 采样", 3)],
        OneWire => [("12 µs", 12), ("13 µs", 13), ("14 µs", 14)],
        _ => [.. Enumerable.Range(1, Ag32AhbMap.MaxWords).Select(i => ($"{i} 个", i))]
    };

    internal static string Rate(Ag32SoftIp p, decimal? clock)
    {
        if (clock is not > 0)
        {
            return "";
        }
        if (p.Kind == OneWire)
        {
            return $"采样 {p.Mode} µs";
        }
        if (p.Kind == Uart485 && p.Parameter > 0)
        {
            return $"{clock * 1000000m / p.Parameter:0.##} Bd";
        }
        if (p.Kind == Spi && p.ActiveTicks > 0 && p.IdleTicks > 0)
        {
            return $"{clock / (p.ActiveTicks + (decimal)p.IdleTicks):0.####} MHz";
        }
        return "";
    }

    internal static string Description(Ag32SoftIp block, decimal? clock) => block.Kind switch
    {
        Sync => "将单比特电平同步到 SYSCLK。短脉冲可能漏采，多位总线需使用握手。" +
                (block.Source == "PAD" ? $"应用后请为 {block.Input} 分配封装脚。" : ""),
        Debounce => (clock > 0 ? $"在 {clock} MHz 下约 {block.Parameter / clock / 1000m:0.######} ms。" : "") +
            "输入连续稳定到指定拍数时更新，抖动会重新计数。",
        Edge => "out 保持到软件清除，pulse 仅一拍。多次边沿合并，同拍新事件优先。复位初值为低。",
        Encoder => (clock > 0 ? $"每 {block.Divider / clock:0.###} µs 采样，滤波窗口约 {block.Parameter * (decimal)block.Divider / clock:0.###} µs。" : "") +
            "A/B 双触发器同步，四倍频、16 位回绕。非法跳变锁存错误。占用状态位 0–22。",
        Pwm => (clock > 0 ? $"死区 {block.DeadTicks * 1000m / clock:0.##} ns。" : "") +
            $"周期边界更新占空比。故障锁存到位 {block.PwmFaultBit}，须先停用再重启。",
        Uart485 => "半双工，发送时忽略回显。可预存下一字节，停止位和保持时间结束后释放 DE。" + Delays(block, clock),
        Spi => "片选前置、两个半周期各 4–4095 拍，保持 3–4095 拍。可跨帧保持片选。" + Delays(block, clock),
        OneWire => $"{block.Pin("dq")} 接双向脚并外接上拉。" +
            (block.StrongPullup ? $"{block.Pin("spu")} 接外部开关，高有效，默认关闭，切勿直连 DQ。温度转换期间锁定总线约 786 ms。" :
                "当前仅支持独立供电，检测到寄生供电会返回 NEEDS_SPU。") +
            $"调用 SX_{block.Name}_StartScan 和 PollScan 逐颗测温。done 只代表一条总线命令完成。",
        Open => $"{block.Package!.Descriptor.Id}  v{block.Package.Descriptor.Version}。din 只接同步信号，外部输入需先经过同步块。应用时保存源码副本。",
        _ when block.Map != null => "未挂载的只读字显示状态。事件写 1 清除。中断是寄存一拍的高电平，建议接边沿捕获的保持位。请在 MCU 端启用中断。",
        _ => $"0x{Ag32AhbMap.BaseAddress:X8} 起按字读写。默认偏移 0x10 读取状态，写 1 清除对应事件。独占 mem_ahb。可自定义地址和权限。"
    };

    private static string Delays(Ag32SoftIp p, decimal? clock) => clock > 0
        ? $"前置 {p.LeadTicks * 1000m / clock:0.##} ns，保持 {p.TailTicks * 1000m / clock:0.##} ns。" : "";
}
